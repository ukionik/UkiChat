using System;
using System.Collections.Generic;
using System.IO;
using Serilog;
using UkiChat.Configuration;
using Xunit;

namespace UkiChat.Tests;

public sealed class LogCleanerTest : IDisposable
{
    private readonly string _tempDir;

    public LogCleanerTest()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ukichat-log-cleaner-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Временный каталог не должен ронять завершение теста
        }
    }

    [Fact]
    public void MaxRetainedDays_IsThirty()
    {
        Assert.Equal(30, LogCleaner.MaxRetainedDays);
    }

    [Fact]
    public void Cleanup_KeepsAllFilesWhenUniqueDaysWithinLimit_EvenAcrossLongGaps()
    {
        // 30 стримов раз в неделю (почти 7 месяцев) — календарный возраст не должен удалять логи.
        var created = new List<string>();
        var date = new DateOnly(2026, 1, 1);
        for (var i = 0; i < 30; i++)
        {
            var stamp = date.ToString("yyyyMMdd");
            created.Add(CreateFile($"log-{stamp}.txt"));
            created.Add(CreateFile($"startup-{stamp}-180000.log"));
            date = date.AddDays(7);
        }

        var result = LogCleaner.Cleanup(_tempDir, LogCleaner.MaxRetainedDays);

        Assert.Equal(new LogCleanupResult(DeletedCount: 0, FailedCount: 0), result);
        Assert.All(created, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void Cleanup_MultipleStreamsInSameDay_CountAsSingleDay()
    {
        // День 1 (самый старый, должен быть удалён при лимите 2): 2 стрима в один день
        var day1Files = new[]
        {
            CreateFile("log-20260110.txt"),
            CreateFile("log-20260110_001.txt"),
            CreateFile("startup-20260110-120000.log"),
            CreateFile("twitch-chat-log-20260110-120000.txt"),
            CreateFile("startup-20260110-200000.log"),
            CreateFile("vk-video-live-chat-20260110-200000.TXT"),
            CreateFile("youtube-chat-20260110-200000.LOG"),
            CreateFile("donation-alerts-20260110-200000.txt")
        };

        // День 2 (сохраняется): 3 запуска за один день
        var day2Files = new[]
        {
            CreateFile("log-20260205.txt"),
            CreateFile("startup-20260205-100000.log"),
            CreateFile("startup-20260205-150000.log"),
            CreateFile("startup-20260205-210000.log"),
            CreateFile("twitch-chat-log-20260205-210000.txt")
        };

        // День 3 (сохраняется): 2 запуска за один день
        var day3Files = new[]
        {
            CreateFile("log-20260401.txt"),
            CreateFile("startup-20260401-190000.log"),
            CreateFile("startup-20260401-220000.log")
        };

        var result = LogCleaner.Cleanup(_tempDir, maxRetainedDays: 2);

        Assert.Equal(new LogCleanupResult(DeletedCount: day1Files.Length, FailedCount: 0), result);
        Assert.All(day1Files, path => Assert.False(File.Exists(path)));
        Assert.All(day2Files, path => Assert.True(File.Exists(path)));
        Assert.All(day3Files, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void Cleanup_ThirtyTwoDays_DeletesOnlyTwoOldestDays()
    {
        var expectedDeleted = new List<string>();
        var expectedKept = new List<string>();

        var date = new DateOnly(2026, 5, 1);
        for (var i = 0; i < 32; i++)
        {
            var stamp = date.ToString("yyyyMMdd");
            var daily = CreateFile($"log-{stamp}.txt");
            var session = CreateFile($"startup-{stamp}-190000.log");

            if (i < 2)
            {
                expectedDeleted.Add(daily);
                expectedDeleted.Add(session);
            }
            else
            {
                expectedKept.Add(daily);
                expectedKept.Add(session);
            }

            date = date.AddDays(3);
        }

        var result = LogCleaner.Cleanup(_tempDir, LogCleaner.MaxRetainedDays);

        Assert.Equal(new LogCleanupResult(DeletedCount: 4, FailedCount: 0), result);
        Assert.All(expectedDeleted, path => Assert.False(File.Exists(path)));
        Assert.All(expectedKept, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public void Cleanup_UsesDateFromFileName_AndFallsBackToLastWriteTime()
    {
        // Дата в имени старая, даже если файл скопирован/изменён сегодня.
        var oldByName = CreateFile("log-20250101.txt", new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Local));
        // В имени нет валидной даты — ориентируемся на LastWriteTime (старый).
        var oldByMtime = CreateFile("custom.log", new DateTime(2025, 6, 15, 12, 0, 0, DateTimeKind.Local));
        // В имени невалидная 8-значная последовательность перед валидной датой.
        var recentWithInvalidPrefix = CreateFile("log-99999999-20261220.txt",
            new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Local));
        // В имени нет даты, но LastWriteTime свежий.
        var recentByMtime = CreateFile("manual-notes.txt", new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Local));

        var result = LogCleaner.Cleanup(_tempDir, maxRetainedDays: 2);

        Assert.Equal(new LogCleanupResult(DeletedCount: 2, FailedCount: 0), result);
        Assert.False(File.Exists(oldByName));
        Assert.False(File.Exists(oldByMtime));
        Assert.True(File.Exists(recentWithInvalidPrefix));
        Assert.True(File.Exists(recentByMtime));
    }

    [Fact]
    public void Cleanup_DoesNotTouchOrCountNonLogFilesOrSubdirectories()
    {
        // Посторонние файлы с более новыми датами не должны вытеснять реальные дни логов.
        var zip = CreateFile("logs-20261225.zip");
        var json = CreateFile("notes-20261224.json");
        var noExtension = CreateFile("README-20261223");

        var subDir = Path.Combine(_tempDir, "saved");
        Directory.CreateDirectory(subDir);
        var nestedOldLog = Path.Combine(subDir, "log-20200101.log");
        File.WriteAllText(nestedOldLog, "keep");

        var logDay1 = CreateFile("log-20260101.txt");
        var logDay2 = CreateFile("log-20260102.txt");

        var result = LogCleaner.Cleanup(_tempDir, maxRetainedDays: 2);

        Assert.Equal(new LogCleanupResult(DeletedCount: 0, FailedCount: 0), result);
        Assert.True(File.Exists(zip));
        Assert.True(File.Exists(json));
        Assert.True(File.Exists(noExtension));
        Assert.True(File.Exists(nestedOldLog));
        Assert.True(File.Exists(logDay1));
        Assert.True(File.Exists(logDay2));
    }

    [Fact]
    public void Cleanup_LockedExpiredFile_IsSkippedWithoutStoppingOthers()
    {
        var lockedFile = CreateFile("startup-20260101-120000.log");
        var deletableFile = CreateFile("log-20260101.txt");
        var keptFile = CreateFile("log-20260102.txt");

        using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = LogCleaner.Cleanup(_tempDir, maxRetainedDays: 1);

        Assert.Equal(new LogCleanupResult(DeletedCount: 1, FailedCount: 1), result);
        Assert.True(File.Exists(lockedFile));
        Assert.False(File.Exists(deletableFile));
        Assert.True(File.Exists(keptFile));
    }

    [Fact]
    public void Cleanup_MissingDirectory_ReturnsZeroWithoutThrowing()
    {
        var missingDir = Path.Combine(_tempDir, "does-not-exist");

        var result = LogCleaner.Cleanup(missingDir, LogCleaner.MaxRetainedDays);

        Assert.Equal(new LogCleanupResult(DeletedCount: 0, FailedCount: 0), result);
    }

    [Fact]
    public void Cleanup_NegativeLimit_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            LogCleaner.Cleanup(_tempDir, maxRetainedDays: -1));
    }

    [Theory]
    [InlineData(RollingInterval.Day)]
    [InlineData(RollingInterval.Infinite)]
    public void SerilogFileSink_AcceptsUnlimitedRetentionConfiguration(RollingInterval rollingInterval)
    {
        var logPath = Path.Combine(_tempDir, rollingInterval == RollingInterval.Day ? "log-.txt" : "session.txt");

        using var logger = new LoggerConfiguration()
            .WriteTo.Async(a => a.File(
                logPath,
                rollingInterval: rollingInterval,
                retainedFileCountLimit: null))
            .CreateLogger();

        logger.Information("test entry");
    }

    private string CreateFile(string name, DateTime? lastWriteLocal = null)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, "log content");
        if (lastWriteLocal.HasValue)
            File.SetLastWriteTime(path, lastWriteLocal.Value);
        return path;
    }
}
