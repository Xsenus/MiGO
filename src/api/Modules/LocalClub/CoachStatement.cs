using System.Globalization;
using System.Text;
using Npgsql;

namespace MiGO.Api.Modules.LocalClub;

internal sealed partial class ClubStore
{
    // Both dates are inclusive in the venue's calendar. Reuse Day as the final date
    // so old serialized commands and their replay fingerprints do not change.
    private static async Task<object> CoachStatement(NpgsqlConnection c,ClubSite site,CoachPayRequest cmd,
        DateTimeOffset midnight,DateOnly today,CancellationToken ct)
    {
        if (cmd.From is not DateOnly first || cmd.Day is not DateOnly last || first>last ||
            first<today.AddDays(-365) || last>today.AddDays(365) || last.DayNumber-first.DayNumber>=31 ||
            cmd.CoachId is <=0 || cmd.Key!=null || cmd.Revision!=null || cmd.Terms!=null || cmd.Before!=null ||
            cmd.Entry!=null || cmd.Version!=null || cmd.Sequence!=null || cmd.Amount!=null || cmd.Reason!=null)
            throw new ClubFailure("invalid");
        if (cmd.CoachId is int coach)
        {
            // An inactive assignment can still have historical postings.
            await using var q = Query(c,"""
                SELECT 1 FROM club.staff_assignment
                WHERE tenant=$1 AND venue=$2 AND actor='coach' AND staff_id=$3
                """,site.Tenant,site.Venue,coach);
            if (await q.ExecuteScalarAsync(ct) is null) throw new ClubFailure("invalid");
        }

        // Bound and validate the entire period before applying the optional filter.
        // Never reprice a statement using the current rules. Empty rules still check
        // each historical quote, the last booking receipt and the payment evidence.
        var start = midnight.AddDays(first.DayNumber-today.DayNumber);
        var lessons = await CoachLessons(c,site,start,[],ct,last.DayNumber-first.DayNumber+1);
        var rows = new List<object>();
        var output = new StringBuilder("Дата занятия;Время;Тренер №;Бронь;Корт;Работа тренера (коп.);" +
            "Основание;Последнее действие;Редакция правила;Версия;Начислено (коп.);Изменение (коп.);Итог (коп.)\r\n");
        long original=0, recorded=0;
        int count=0, voided=0;
        foreach (var lesson in lessons)
        {
            var entry = lesson.Entry;
            if (cmd.CoachId is int selected && entry.CoachId!=selected) continue;
            var slot = ClubRules.Local(entry.Starts);
            var date = ClubRules.Date(slot);
            var time = ClubRules.Time(slot);
            var number = ClubEntry.Reference(entry.Number);
            var posted = lesson.Posted;
            var amount = lesson.OriginalAmount;
            var delta = posted?.Amount-amount;
            if (posted!=null)
            {
                original=checked(original+amount!.Value);
                recorded=checked(recorded+posted.Amount);
                count++;
                if (posted.Reason=="void") voided++;
            }
            rows.Add(new { date,start=time,entry.CoachId,number,entry.Court,lesson.Estimate.Fee,
                outcome=posted?.Outcome,reason=posted?.Reason,ruleRevision=posted?.RuleRevision,
                sequence=posted?.Sequence,original=amount,delta,recorded=posted?.Amount });
            // No names, comments or submitted text in the CSV. Missing postings stay blank.
            var outcome = posted?.Outcome switch
            {
                "lesson"=>"Занятие", "cancelled"=>"Отмена", "no_show"=>"Неявка",
                null=>"", _=>throw new ClubFailure("inconsistent")
            };
            var action = posted?.Reason switch
            {
                "lesson" or "cancelled" or "no_show"=>"Начисление", "void"=>"Аннулирование",
                "rate_error"=>"Исправление суммы", "attendance_error"=>"Исправление посещения",
                null=>"Нет записи", _=>throw new ClubFailure("inconsistent")
            };
            output.Append(CultureInfo.InvariantCulture,
                $"{date};{time};{entry.CoachId};{number};{entry.Court};{lesson.Estimate.Fee};{outcome};{action};{posted?.RuleRevision};{posted?.Sequence};{amount};{delta};{posted?.Amount}\r\n");
        }
        var total = new { posted=count,unposted=rows.Count-count,voided,original,delta=recorded-original,recorded };
        return new { from=first,through=last,cmd.CoachId,rows,total,csv=output.ToString() };
    }
}
