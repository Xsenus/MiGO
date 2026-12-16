using System.Globalization;

namespace MiGO.Api.Modules.Schedule;

internal static class ScheduleImportTemplate
{
    internal const string Header = "kind;start_utc;end_utc";

    // Пример на синтетических датах. Шаблон не задаёт рабочие часы, часовой пояс или периодичность клуба.
    internal const string Example = """
        kind;start_utc;end_utc
        opening;2027-01-12T09:00:00Z;2027-01-12T17:00:00Z
        break;2027-01-12T12:00:00+00:00;2027-01-12T12:30:00+00:00
        closed;2027-01-12T16:00:00Z;2027-01-12T17:00:00Z
        """;
}

internal enum ScheduleImportState { Unavailable, NeedsCorrection, NoChanges, PreviewReady }
internal enum ScheduleImportCode
{
    Candidate,
    AlreadyInPolicy,
    RepeatInFile,
    InputTooLarge,
    InvalidLineEnding,
    InvalidHeader,
    NoRows,
    TooManyRows,
    InvalidColumns,
    InvalidKind,
    InvalidUtc,
    InvalidInterval,
    OutsideHorizon,
    PolicyCapacityExceeded
}

internal sealed record ScheduleImportLine(int? Number, ScheduleImportCode Code, int? FirstLine = null)
{
    internal bool IsError => Code is not (
        ScheduleImportCode.Candidate or ScheduleImportCode.AlreadyInPolicy or ScheduleImportCode.RepeatInFile);

    internal string Message => Code switch
    {
        ScheduleImportCode.Candidate => "Новое правило для предварительного просмотра.",
        ScheduleImportCode.AlreadyInPolicy => "Такое правило уже есть в выбранном расписании.",
        ScheduleImportCode.RepeatInFile => $"Повтор правила из строки {FirstLine}.",
        ScheduleImportCode.InputTooLarge => "Шаблон превышает 32 768 символов.",
        ScheduleImportCode.InvalidLineEnding => "Допустим перенос строки LF или CRLF, без одиночного CR.",
        ScheduleImportCode.InvalidHeader => "Нужен заголовок kind;start_utc;end_utc в этом порядке.",
        ScheduleImportCode.NoRows => "После заголовка нужна хотя бы одна строка.",
        ScheduleImportCode.TooManyRows => "В запросе может быть не более 256 строк данных.",
        ScheduleImportCode.InvalidColumns => "Нужны ровно три поля через точку с запятой.",
        ScheduleImportCode.InvalidKind => "Допустимы opening, break и closed.",
        ScheduleImportCode.InvalidUtc => "Нужна однозначная дата UTC: YYYY-MM-DDThh:mm:ssZ или +00:00.",
        ScheduleImportCode.InvalidInterval => "Конец должен быть позже начала.",
        ScheduleImportCode.OutsideHorizon => "Весь интервал должен помещаться в разрешённый горизонт.",
        ScheduleImportCode.PolicyCapacityExceeded => "Добавление превысит предел 256 интервалов расписания.",
        _ => "Строку не удалось проверить."
    };
}

internal sealed record ScheduleImportReport(ScheduleImportState State, IReadOnlyList<ScheduleImportLine> Lines)
{
    internal int Candidates => Lines.Count(line => line.Code == ScheduleImportCode.Candidate);
    internal int AlreadyInPolicy => Lines.Count(line => line.Code == ScheduleImportCode.AlreadyInPolicy);
    internal int Repeats => Lines.Count(line => line.Code == ScheduleImportCode.RepeatInFile);
    internal int Errors => Lines.Count(line => line.IsError);
}

internal static class ScheduleImportPreview
{
    internal const int MaxCharacters = 32_768;
    internal const int MaxRows = 256;

    internal static ScheduleImportReport Analyze(ScheduleReadScope? scope, string? input)
    {
        // Из файла не берём ID клуба/площадки/ресурса и не ищем другие области при отказе.
        if (scope is not { Policy: not null } || !scope.Policy.IsValidFor(scope.Resource))
        {
            return new(ScheduleImportState.Unavailable, []);
        }

        if (input is { Length: > MaxCharacters })
        {
            return Reject(null, ScheduleImportCode.InputTooLarge);
        }
        if (input is not null && FindBareCarriageReturn(input) is int invalidLine)
        {
            return Reject(invalidLine, ScheduleImportCode.InvalidLineEnding);
        }

        using var text = new StringReader(input ?? "");
        var header = text.ReadLine();
        if (header != ScheduleImportTemplate.Header && header != "\uFEFF" + ScheduleImportTemplate.Header)
        {
            return Reject(1, ScheduleImportCode.InvalidHeader);
        }

        var policy = scope.Policy;
        var known = RulesOf(policy);
        var plannedIntervals = policy.Openings.Count + policy.Breaks.Count + policy.ClosedExceptions.Count;
        var firstLines = new Dictionary<TemplateRule, int>();
        var report = new List<ScheduleImportLine>();
        while (text.ReadLine() is { } line)
        {
            var number = report.Count + 2; // Нумерация включает заголовок.
            if (report.Count == MaxRows)
            {
                // Загруженный сверх лимита пакет не имеет даже частичного результата dry-run.
                return Reject(number, ScheduleImportCode.TooManyRows);
            }

            if (ReadRule(line, policy.Horizon, out var rule) is { } error)
            {
                report.Add(new(number, error));
            }
            // Запоминаем первую каноническую строку даже при переполнении политики.
            // Повтор ссылается на неё, не стирая исходную ошибку и не становясь кандидатом.
            else if (!firstLines.TryAdd(rule, number))
            {
                report.Add(new(number, ScheduleImportCode.RepeatInFile, firstLines[rule]));
            }
            else if (known.Contains(rule))
            {
                report.Add(new(number, ScheduleImportCode.AlreadyInPolicy));
            }
            else if (plannedIntervals == ScheduleReadLimits.PolicyWindows)
            {
                report.Add(new(number, ScheduleImportCode.PolicyCapacityExceeded));
            }
            else
            {
                plannedIntervals++;
                report.Add(new(number, ScheduleImportCode.Candidate));
            }
        }

        if (report.Count == 0)
        {
            return Reject(2, ScheduleImportCode.NoRows);
        }

        var state = report.Exists(line => line.IsError) ? ScheduleImportState.NeedsCorrection :
            report.Exists(line => line.Code == ScheduleImportCode.Candidate)
                ? ScheduleImportState.PreviewReady
                : ScheduleImportState.NoChanges;
        return new(state, report.AsReadOnly());
    }

    private static ScheduleImportReport Reject(int? number, ScheduleImportCode code) =>
        new(ScheduleImportState.NeedsCorrection, Array.AsReadOnly(new[] { new ScheduleImportLine(number, code) }));

    private static int? FindBareCarriageReturn(string input)
    {
        // StringReader сам принимает одиночный CR; здесь считаем только разрешённые разделители.
        var line = 1;
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '\r' && (i + 1 == input.Length || input[i + 1] != '\n'))
                return line;
            if (input[i] == '\n')
                line++;
        }
        return null;
    }

    private static HashSet<TemplateRule> RulesOf(AvailabilityPolicy policy)
    {
        var rules = new HashSet<TemplateRule>();
        foreach (var opening in policy.Openings)
            rules.Add(new(TemplateKind.Opening, opening));
        foreach (var pause in policy.Breaks)
            rules.Add(new(TemplateKind.Break, pause));
        foreach (var exception in policy.ClosedExceptions)
            rules.Add(new(TemplateKind.Closed, exception));
        return rules;
    }

    private static ScheduleImportCode? ReadRule(string line, ScheduleWindow horizon, out TemplateRule rule)
    {
        rule = default;
        var row = line.AsSpan();
        var first = row.IndexOf(';');
        if (first < 0)
            return ScheduleImportCode.InvalidColumns;

        var rest = row[(first + 1)..];
        var second = rest.IndexOf(';');
        if (second < 0 || rest[(second + 1)..].Contains(';'))
            return ScheduleImportCode.InvalidColumns;

        var kind = row[..first] switch
        {
            "opening" => TemplateKind.Opening,
            "break" => TemplateKind.Break,
            "closed" => TemplateKind.Closed,
            _ => TemplateKind.Invalid,
        };
        if (kind == TemplateKind.Invalid)
            return ScheduleImportCode.InvalidKind;

        if (!ParseUtc(rest[..second], out var start) || !ParseUtc(rest[(second + 1)..], out var end))
            return ScheduleImportCode.InvalidUtc;

        var window = new ScheduleWindow(start, end);
        if (!window.Valid)
            return ScheduleImportCode.InvalidInterval;
        if (!horizon.Covers(window))
            return ScheduleImportCode.OutsideHorizon;

        rule = new(kind, window);
        return null;
    }

    private static bool ParseUtc(ReadOnlySpan<char> cell, out DateTimeOffset value)
    {
        // Две явные формы UTC дают один канонический ключ. Местное время и неизвестное -00:00 не принимаем.
        var utc = (cell.Length == 20 && cell.EndsWith("Z", StringComparison.Ordinal)) ||
                  (cell.Length == 25 && cell.EndsWith("+00:00", StringComparison.Ordinal));
        value = default;
        return utc && DateTimeOffset.TryParseExact(cell[..19], "yyyy-MM-dd'T'HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }

    private enum TemplateKind { Invalid, Opening, Break, Closed }
    private readonly record struct TemplateRule(TemplateKind Kind, ScheduleWindow Window);
}
