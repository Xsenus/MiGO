namespace MiGO.Stand;

internal sealed record StandSocket(string Path, string Run)
{
    internal const string Database = "migo_stand";
    internal const int Port = 5432;

    internal static bool IsPassword(string? value) =>
        value is not null && value.Length == 48 && value.All(char.IsAsciiHexDigitLower);

    // Npgsql трактует запятую в Host как список серверов. Во всём каноническом
    // пути допускаем только символы однозначного абсолютного Unix-пути.
    internal static bool IsSingleUnixHostPath(string path) =>
        path.StartsWith('/') && path.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '/' or '-' or '_' or '.');

    internal static StandSocket? Find(string? path)
    {
        if (!OperatingSystem.IsLinux() || path is null || !System.IO.Path.IsPathFullyQualified(path))
        {
            return null;
        }

        try
        {
            var info = new DirectoryInfo(path);
            var suffix = info.Name.StartsWith("migo-stand-", StringComparison.Ordinal)
                ? info.Name["migo-stand-".Length..] : "";
            if (!IsSingleUnixHostPath(info.FullName) || suffix.Length == 0 ||
                !suffix.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') ||
                !string.Equals(info.Parent?.FullName,
                    System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetTempPath()), StringComparison.Ordinal) ||
                !info.Exists || info.LinkTarget is not null ||
                File.GetUnixFileMode(info.FullName) != (UnixFileMode.UserRead |
                    UnixFileMode.UserWrite | UnixFileMode.UserExecute))
            {
                return null;
            }

            // Принимаем только прямой файл сокета внутри созданного orchestrator каталога.
            var socketFile = new FileInfo(System.IO.Path.Combine(info.FullName, $".s.PGSQL.{Port}"));
            return socketFile.LinkTarget is null ? new StandSocket(info.FullName, info.Name) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
