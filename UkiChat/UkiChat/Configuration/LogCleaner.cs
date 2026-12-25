using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UkiChat.Diagnostics;

namespace UkiChat.Configuration;

/// <summary>Результат одного прохода очистки каталога логов.</summary>
internal readonly record struct LogCleanupResult(int DeletedCount, int FailedCount);

/// <summary>
///     Удаляет устаревшие файлы логов из <see cref="AppPaths.LogsDirectory" />.
///
///     Встроенная ротация Serilog (retainedFileTimeLimit) обслуживает только суточный файл
///     <c>log-.txt</c>. Логи площадок (<c>twitch-chat-log-*.txt</c>, <c>vk-video-live-chat-*.txt</c>,
///     <c>youtube-chat-*.txt</c>, <c>donation-alerts-*.txt</c>) и стартовая диагностика
///     (<c>startup-*.log</c>) заводят новый файл на каждую сессию и без отдельной очистки
///     копились бы бесконечно.
/// </summary>
internal static class LogCleaner
{
    /// <summary>Сколько храним файлы логов. Всё, что не обновлялось дольше, удаляется.</summary>
    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(30);

    // Приложение может работать неделями без перезапуска — повторяем очистку раз в сутки.
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromDays(1);

    private static int _periodicCleanupStarted;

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
            var result = Cleanup(AppPaths.LogsDirectory, RetentionPeriod, DateTime.UtcNow);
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
    ///     Удаляет в <paramref name="logsDirectory" /> файлы логов (<c>.log</c> и <c>.txt</c>),
    ///     чьё время последнего изменения старше <paramref name="utcNow" /> − <paramref name="retention" />.
    ///     Вложенные каталоги и файлы с другими расширениями не трогает; заблокированные файлы
    ///     пропускает, не прерывая очистку остальных.
    /// </summary>
    internal static LogCleanupResult Cleanup(string logsDirectory, TimeSpan retention, DateTime utcNow)
    {
        if (retention < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(retention), "Срок хранения логов не может быть отрицательным");

        if (string.IsNullOrWhiteSpace(logsDirectory) || !Directory.Exists(logsDirectory))
            return new LogCleanupResult(0, 0);

        var cutoffUtc = utcNow - retention;
        var deleted = 0;
        var failed = 0;

        foreach (var filePath in Directory.EnumerateFiles(logsDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            if (!IsLogFile(filePath))
                continue;

            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists || info.LastWriteTimeUtc >= cutoffUtc)
                    continue;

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
