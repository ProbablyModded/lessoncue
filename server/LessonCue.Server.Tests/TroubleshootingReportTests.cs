using LessonCue.Server;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace LessonCue.Server.Tests;

public sealed class TroubleshootingReportTests
{
    [Fact]
    public void MediaIssuesExposeStableCodesAndExactEvidence()
    {
        var now = DateTimeOffset.UtcNow;
        var asset = new MediaDiagnosticSnapshot(
            Id: Guid.NewGuid(),
            FileName: "lesson.mp4",
            RelativePath: "originals/lesson.mp4",
            ContentType: "video/mp4",
            SizeBytes: 1234,
            Sha256: "expected",
            CreatedAt: now,
            ProcessingStatus: "ready",
            ProcessingError: "Media analysis is waiting for the processing runtime.",
            CompatibilityStatus: "pending",
            CompatibilityError: null,
            CompatibilityPath: null,
            CompatibilitySha256: null,
            CompatibilitySizeBytes: null,
            VideoCodec: "h264",
            AudioCodec: "aac",
            Width: 1920,
            Height: 1080,
            OfflineEligible: true,
            Version: 1,
            StoragePolicy: "retained",
            SourceKind: "upload",
            OriginalFile: new MediaFileDiagnostic(
                "originals/lesson.mp4", true, 1234, "expected", true, "expected", true, null),
            CompatibilityFile: null,
            Transcodes: []);

        var issues = TroubleshootingIssueBuilder.Build([], [], [asset], [], []);

        var issue = Assert.Single(issues, item => item.Code == "LC.MEDIA.PROCESSING.DEFERRED");
        Assert.Equal("warning", issue.Severity);
        Assert.Contains("processing runtime", issue.Evidence, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OfflineEligible=True", issue.Evidence, StringComparison.Ordinal);
    }

    [Fact]
    public void Intentional_document_conversion_notice_is_not_reported_as_a_failure()
    {
        var asset = Snapshot(
            fileName: "lesson.pptx",
            relativePath: "lesson.pptx",
            contentType: "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            processingStatus: "ready",
            processingError: "Use Convert to slides in the Media Library to make this document screen-ready.",
            compatibilityStatus: "not-needed",
            offlineEligible: false,
            sourceKind: "upload");

        var issues = TroubleshootingIssueBuilder.Build([], [], [asset], [], []);

        Assert.Empty(issues);
        Assert.False(TroubleshootingIssueBuilder.HasActionableMediaAttention(asset));
    }

    [Fact]
    public void YouTube_streaming_fallback_is_not_reported_as_a_failed_import()
    {
        var asset = Snapshot(
            fileName: "YouTube video",
            relativePath: "",
            contentType: "video/mp4",
            processingStatus: "ready",
            processingError: "Offline download is unavailable; the original YouTube link remains available for streaming. Fatal process out of memory.",
            compatibilityStatus: "not-needed",
            offlineEligible: false,
            sourceKind: "youtube-download");

        var issues = TroubleshootingIssueBuilder.Build([], [], [asset], [], []);

        Assert.Empty(issues);
        Assert.False(TroubleshootingIssueBuilder.HasActionableMediaAttention(asset));
    }

    [Fact]
    public void Streaming_only_links_do_not_report_pending_compatibility_work()
    {
        var asset = Snapshot(
            fileName: "www.youtube.com",
            relativePath: "",
            contentType: "text/html",
            processingStatus: "ready",
            processingError: null,
            compatibilityStatus: "pending",
            offlineEligible: false,
            sourceKind: "link");

        var issues = TroubleshootingIssueBuilder.Build([], [], [asset], [], []);

        Assert.Empty(issues);
    }

    [Fact]
    public void SuccessfulAuditWithFailureWordIsNotReportedAsAnIssue()
    {
        var audit = new AuditEvent
        {
            Action = "troubleshooting.email.sent",
            Object = Guid.NewGuid().ToString(),
            Result = "success",
            Summary = "Failures-only report delivered through brevo."
        };

        var issues = TroubleshootingIssueBuilder.Build([], [audit], [], [], []);

        Assert.DoesNotContain(issues, item => item.Code.StartsWith("LC.AUDIT.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FailureAuditFilterKeepsRecentFailuresAndDropsHistoryAndSuccesses()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new LessonCueDb(
            new DbContextOptionsBuilder<LessonCueDb>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var now = DateTimeOffset.UtcNow;
        db.AuditEvents.AddRange(
            new AuditEvent
            {
                Timestamp = now.AddHours(-1),
                Action = "media.processing.failed",
                Object = Guid.NewGuid().ToString(),
                Result = "failed",
                Summary = "recent failure"
            },
            new AuditEvent
            {
                Timestamp = now.AddHours(-2),
                Action = "troubleshooting.email.sent",
                Object = Guid.NewGuid().ToString(),
                Result = "success",
                Summary = "Failures-only report delivered through brevo."
            },
            new AuditEvent
            {
                Timestamp = now.AddDays(-8),
                Action = "troubleshooting.email.failed",
                Object = Guid.NewGuid().ToString(),
                Result = "failed",
                Summary = "expired provider failure"
            });
        await db.SaveChangesAsync(ct);

        var candidates = await db.AuditEvents.AsNoTracking().ToListAsync(ct);
        var retained = TroubleshootingReportBuilder.ApplyFailureAuditFilter(candidates, now).ToList();

        var failure = Assert.Single(retained);
        Assert.Equal("recent failure", failure.Summary);
        Assert.Empty(TroubleshootingReportBuilder.ApplyFailureAuditFilter(
            candidates, now, errorsSince: failure.Timestamp, errorsThrough: now));
        Assert.Empty(TroubleshootingReportBuilder.ApplyFailureAuditFilter(
            candidates, now, errorsSince: now.AddHours(-2), errorsThrough: failure.Timestamp.AddTicks(-1)));
        Assert.Single(TroubleshootingReportBuilder.ApplyFailureAuditFilter(
            candidates, now, errorsSince: now.AddHours(-2), errorsThrough: failure.Timestamp));
    }

    [Theory]
    [InlineData(null, "never-reported")]
    [InlineData(1, "fresh")]
    [InlineData(48, "fresh")]
    [InlineData(49, "stale")]
    public void ClassifiesScreenDiagnosticFreshness(int? hoursAgo, string expected)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(expected, TroubleshootingIssueBuilder.GetScreenDiagnosticFreshness(
            hoursAgo is { } hours ? now.AddHours(-hours) : null, now));
    }

    [Fact]
    public void PullEndpointAuthorizationUsesTheDedicatedBearerToken()
    {
        const string variable = TroubleshootingReportPullService.TokenEnvironmentVariable;
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "test-report-token");
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer test-report-token";
            Assert.True(TroubleshootingReportPullService.IsConfigured);
            Assert.True(TroubleshootingReportPullService.Authorize(context.Request));

            context.Request.Headers.Authorization = "Bearer wrong-token";
            Assert.False(TroubleshootingReportPullService.Authorize(context.Request));
            context.Request.Headers.Authorization = "test-report-token";
            Assert.False(TroubleshootingReportPullService.Authorize(context.Request));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public void PullUrlUsesTheConfiguredPublicBaseUrl()
    {
        var organization = new Organization
        {
            Name = "Test",
            PublicBaseUrl = "https://lessoncue.net/"
        };

        Assert.Equal("https://lessoncue.net/report.log",
            TroubleshootingReportPullService.EndpointUrl(organization));
    }

    private static MediaDiagnosticSnapshot Snapshot(
        string fileName,
        string relativePath,
        string contentType,
        string processingStatus,
        string? processingError,
        string compatibilityStatus,
        bool offlineEligible,
        string sourceKind) =>
        new(
            Guid.NewGuid(), fileName, relativePath, contentType, 1234, "expected", DateTimeOffset.UtcNow,
            processingStatus, processingError, compatibilityStatus, null, null, null, null,
            null, null, null, null, offlineEligible, 1, "lesson", sourceKind,
            relativePath.Length == 0
                ? null
                : new MediaFileDiagnostic(relativePath, true, 1234, "expected", true, "expected", true, null),
            null, []);
}
