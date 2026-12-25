using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UkiChat.Diagnostics;

namespace UkiChat.Configuration;

/// <summary>Результат одного прохода очистки каталога логов.</summary>
internal readonly record struct LogCleanupResult(int DeletedCount, int FailedCount);

/// <summary>
///     Удаляет устаревшие файлы логов из <see cref="AppPaths.LogsDirectory" />, оставляя
///     последние <see cref="MaxRetainedDays" /> уникальных дней, в которые писались логи.
///
///     Несколько запусков/стримов в один и тот же день группируются по дате и считаются
///     одним днём (одним стримом), а дни простоя без запусков не сокращают историю.
///     Дата берётся из имени файла (формат <c>yyyyMMdd</c>, который используют и Serilog,
///     и сессионные логи, и <see cref="StartupDiagnostics" />), а при отсутствии даты в имени —
///     по локальному времени последнего изменения файла.
/// </summary>
internal static partial class LogCleaner
{
    /// <summary>Сколько последних активных дней (стримов) храним в папке логов.</summary>
    public const int MaxRetainedDays = 30;

    // Приложение может работать несколько дней без перезапуска — повторяем очистку раз в сутки.
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromDays(1);

    private static int _periodicCleanupStarted;

    // Ищет дату yyyyMMdd как отдельный токен в имени файла без расширения:
    // log-20261225, log-20261225_001, startup-20261225-231047, twitch-chat-log-20261225-231047 и т.п.
    [GeneratedRegex(@"(?<=^|[-_])(?<date>\d{8})(?=$|[-_])", RegexOptions.CultureInvariant)]
    private static partial Regex FileNameDateRegex();

    /// <summary>
    ///     Запускает фоновую очистку логов: сразу на старте и далее раз в сутки.
    ///     Повторные вызовы игнорируются.
    /// </summary>
    public static void StartPeriodicCleanup()
    {
        if (Interlocked.Exchange(ref _periodicCleanupStarted, 1) != 0)
            return;

        _ = Task.Run(PeriodicCleanupLoopAsync);
    }

    /// <summary>Выполняет один проход очистки каталога логов приложения.</summary>
    public static LogCleanupResult CleanupOldLogs()
    {
        try
        {
            var result = Cleanup(AppPaths.LogsDirectory, MaxRetainedDays);
            if (result.DeletedCount > 0 || result.FailedCount > 0)
            {
                StartupDiagnostics.Log("log-cleanup",
                    $"Удалено устаревших логов: {result.DeletedCount}" +
                    (result.FailedCount > 0 ? $", не удалось удалить: {result.FailedCount}" : string.Empty));
            }

            return result;
        }
        catch (Exception ex)
        {
            StartupDiagnostics.LogError("log-cleanup", "Очистка устаревших логов не удалась", ex);
            return new LogCleanupResult(0, 0);
        }
    }

    /// <summary>
    ///     Оставляет в <paramref name="logsDirectory" /> файлы логов (<c>.log</c> и <c>.txt</c>)
    ///     только за последние <paramref name="maxRetainedDays" /> уникальных дат; всё более старое удаляет.
    ///     Вложенные каталоги и файлы с другими расширениями не трогает; заблокированные файлы
    ///     пропускает, не прерывая очистку остальных.
    /// </summary>
    internal static LogCleanupResult Cleanup(string logsDirectory, int maxRetainedDays)
    {
        if (maxRetainedDays < 0)
            throw new ArgumentOutOfRangeException(nameof(maxRetainedDays),
                "Количество хранимых дней с логами не может быть отрицательным");

        if (string.IsNullOrWhiteSpace(logsDirectory) || !Directory.Exists(logsDirectory))
            return new LogCleanupResult(0, 0);

        var logFiles = new List<(FileInfo Info, DateOnly Date)>();
        foreach (var filePath in Directory.EnumerateFiles(logsDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!IsLogFile(filePath))
                continue;

            var info = new FileInfo(filePath);
            if (!info.Exists)
                continue;

            logFiles.Add((info, ResolveLogDate(info)));
        }

        var expiredFiles = logFiles
            .GroupBy(f => f.Date)
            .OrderByDescending(g => g.Key)
            .Skip(maxRetainedDays)
            .SelectMany(g => g);

        var deleted = 0;
        var failed = 0;

        foreach (var (info, _) in expiredFiles)
        {
            try
            {
                info.Delete();
                deleted++;
            }
            catch
            {
                // Файл может быть открыт текущим процессом, редактором или антивирусом —
                // пропускаем его, чтобы не сорвать удаление остальных устаревших файлов.
                failed++;
            }
        }

        return new LogCleanupResult(deleted, failed);
    }

    internal static DateOnly ResolveLogDate(FileInfo fileInfo)
    {
        var nameWithoutExtension = Path.GetFileNameWithoutExtension(fileInfo.Name);
        foreach (Match match in FileNameDateRegex().Matches(nameWithoutExtension))
        {
            if (DateOnly.TryParseExact(
                    match.Groups["date"].Value,
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsedDate))
            {
                return parsedDate;
            }
        }

        return DateOnly.FromDateTime(fileInfo.LastWriteTime);
    }

    private static bool IsLogFile(string filePath)
    {
        var extension = Path.GetExtension(filePath);
        return extension.Equals(".log", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task PeriodicCleanupLoopAsync()
    {
        while (true)
        {
            CleanupOldLogs();
            await Task.Delay(CleanupInterval);
        }
        // ReSharper disable once FunctionNeverReturns
    }
}
