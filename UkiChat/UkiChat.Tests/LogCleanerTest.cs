using System;
using System.IO;
using Serilog;
using UkiChat.Configuration;
using Xunit;

namespace UkiChat.Tests;

public sealed class LogCleanerTest : IDisposable
{
    private readonly string _tempDir;
    private readonly DateTime _nowUtc = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);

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
    public void RetentionPeriod_IsThirtyDays()
    {
        Assert.Equal(TimeSpan.FromDays(30), LogCleaner.RetentionPeriod);
    }

    [Fact]
    public void Cleanup_DeletesLogAndTxtFilesOlderThanRetention_AndKeepsRecentOnes()
    {
        var oldStartup = CreateFile("startup-20261101-120000.log", _nowUtc.AddDays(-31));
        var oldDaily = CreateFile("log-20261124.txt", _nowUtc.AddDays(-30).AddSeconds(-1));
        var oldTwitch = CreateFile("twitch-chat-log-20261110-180000.txt", _nowUtc.AddDays(-45));
        var oldVk = CreateFile("vk-video-live-chat-20261110-180000.TXT", _nowUtc.AddDays(-40));
        var oldYouTube = CreateFile("youtube-chat-20261110-180000.LOG", _nowUtc.AddDays(-35));
        var oldDonationAlerts = CreateFile("donation-alerts-20261110-180000.txt", _nowUtc.AddDays(-60));

        var boundaryFile = CreateFile("log-20261125.txt", _nowUtc.AddDays(-30));
        var recentLog = CreateFile("startup-20261224-120000.log", _nowUtc.AddDays(-1));
        var todayLog = CreateFile("log-20261225.txt", _nowUtc);

        var result = LogCleaner.Cleanup(_tempDir, LogCleaner.RetentionPeriod, _nowUtc);

        Assert.Equal(new LogCleanupResult(DeletedCount: 6, FailedCount: 0), result);

        Assert.False(File.Exists(oldStartup));
        Assert.False(File.Exists(oldDaily));
        Assert.False(File.Exists(oldTwitch));
        Assert.False(File.Exists(oldVk));
        Assert.False(File.Exists(oldYouTube));
        Assert.False(File.Exists(oldDonationAlerts));

        Assert.True(File.Exists(boundaryFile));
        Assert.True(File.Exists(recentLog));
        Assert.True(File.Exists(todayLog));
    }

    [Fact]
    public void Cleanup_DoesNotTouchNonLogFilesOrSubdirectories()
    {
        var oldZip = CreateFile("logs-backup.zip", _nowUtc.AddDays(-90));
        var oldJson = CreateFile("notes.json", _nowUtc.AddDays(-90));
        var noExtension = CreateFile("README", _nowUtc.AddDays(-90));

        var subDir = Path.Combine(_tempDir, "saved");
        Directory.CreateDirectory(subDir);
        var nestedOldLog = Path.Combine(subDir, "old.log");
        File.WriteAllText(nestedOldLog, "keep");
        File.SetLastWriteTimeUtc(nestedOldLog, _nowUtc.AddDays(-90));

        var result = LogCleaner.Cleanup(_tempDir, LogCleaner.RetentionPeriod, _nowUtc);

        Assert.Equal(new LogCleanupResult(DeletedCount: 0, FailedCount: 0), result);
        Assert.True(File.Exists(oldZip));
        Assert.True(File.Exists(oldJson));
        Assert.True(File.Exists(noExtension));
        Assert.True(File.Exists(nestedOldLog));
    }

    [Fact]
    public void Cleanup_LockedOldFile_IsSkippedWithoutStoppingOthers()
    {
        var lockedFile = CreateFile("locked.log", _nowUtc.AddDays(-40));
        var deletableFile = CreateFile("old.txt", _nowUtc.AddDays(-40));

        using var lockStream = new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var result = LogCleaner.Cleanup(_tempDir, LogCleaner.RetentionPeriod, _nowUtc);

        Assert.Equal(new LogCleanupResult(DeletedCount: 1, FailedCount: 1), result);
        Assert.True(File.Exists(lockedFile));
        Assert.False(File.Exists(deletableFile));
    }

    [Fact]
    public void Cleanup_MissingDirectory_ReturnsZeroWithoutThrowing()
    {
        var missingDir = Path.Combine(_tempDir, "does-not-exist");

        var result = LogCleaner.Cleanup(missingDir, LogCleaner.RetentionPeriod, _nowUtc);

        Assert.Equal(new LogCleanupResult(DeletedCount: 0, FailedCount: 0), result);
    }

    [Fact]
    public void Cleanup_NegativeRetention_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            LogCleaner.Cleanup(_tempDir, TimeSpan.FromDays(-1), _nowUtc));
    }

    [Theory]
    [InlineData(RollingInterval.Day, true)]
    [InlineData(RollingInterval.Infinite, false)]
    public void SerilogFileSink_AcceptsThirtyDayRetentionConfiguration(
        RollingInterval rollingInterval, bool withTimeLimit)
    {
        var logPath = Path.Combine(_tempDir, rollingInterval == RollingInterval.Day ? "log-.txt" : "session.txt");
        var timeLimit = withTimeLimit ? LogCleaner.RetentionPeriod : (TimeSpan?)null;

        using var logger = new LoggerConfiguration()
            .WriteTo.Async(a => a.File(
                logPath,
                rollingInterval: rollingInterval,
                retainedFileCountLimit: null,
                retainedFileTimeLimit: timeLimit))
            .CreateLogger();

        logger.Information("test entry");
    }

    private string CreateFile(string name, DateTime lastWriteUtc)
    {
        var path = Path.Combine(_tempDir, name);
        File.WriteAllText(path, "log content");
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }
}
