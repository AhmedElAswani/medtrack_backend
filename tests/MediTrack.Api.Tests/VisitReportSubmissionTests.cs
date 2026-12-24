using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.Representative;
using MediTrack.Api.Controllers;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;
using Xunit;

namespace MediTrack.Api.Tests;

public sealed class VisitReportSubmissionTests
{
    [Fact]
    public async Task FirstSubmissionCreatesVersionOneAndCompletesVisit()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-first-start");
        Visit visitBefore;
        await using (var beforeDb = scenario.CreateDbContext())
        {
            visitBefore = await beforeDb.Visits
                .AsNoTracking()
                .SingleAsync(candidate => candidate.Id == started.VisitId);
        }

        var submittedAtBeforeRequest = DateTime.UtcNow;

        var result = await SubmitAsync(
            scenario,
            started.VisitId,
            "report-first",
            new SubmitVisitReportRequest(
                "  Visit summary  ",
                "  Follow-up notes  ",
                " \t "));

        var response = AssertCreated(result);
        Assert.Equal(started.VisitId, response.VisitId);
        Assert.Equal(1, response.VersionNumber);
        Assert.Equal("Visit summary", response.Summary);
        Assert.Equal("Follow-up notes", response.Notes);
        Assert.Null(response.NextStep);
        Assert.Equal("PendingReview", response.Status);
        Assert.InRange(response.SubmittedAtUtc, submittedAtBeforeRequest, DateTime.UtcNow);

        await using var db = scenario.CreateDbContext();
        var visit = await db.Visits.SingleAsync(candidate => candidate.Id == started.VisitId);
        var report = await db.VisitReports.SingleAsync(
            candidate => candidate.Id == response.ReportId);
        Assert.Equal("Completed", visit.Status);
        PostgreSqlTestAssertions.EqualTimestamp(response.SubmittedAtUtc, visit.CompletedAtUtc!.Value);
        Assert.Equal(visitBefore.TaskId, visit.TaskId);
        Assert.Equal(visitBefore.RepresentativeId, visit.RepresentativeId);
        Assert.Equal(visitBefore.CustomerId, visit.CustomerId);
        Assert.Equal(visitBefore.CustomerLatitude, visit.CustomerLatitude);
        Assert.Equal(visitBefore.CustomerLongitude, visit.CustomerLongitude);
        Assert.Equal(visitBefore.StartedAtUtc, visit.StartedAtUtc);
        Assert.Equal(visitBefore.CheckInLatitude, visit.CheckInLatitude);
        Assert.Equal(visitBefore.CheckInLongitude, visit.CheckInLongitude);
        Assert.Equal(visitBefore.CheckInAccuracyMeters, visit.CheckInAccuracyMeters);
        Assert.Equal(scenario.CompanyId, report.CompanyId);
        Assert.Equal(scenario.RepresentativeId, report.SubmittedByUserId);
        Assert.Equal(response.ReportId, report.Id);
        Assert.Equal(1, report.VersionNumber);
        Assert.Equal("Visit summary", report.Summary);
        Assert.Equal("Follow-up notes", report.Notes);
        Assert.Null(report.NextStep);
        Assert.Equal("PendingReview", report.Status);
        var notification = await db.CompanyNotifications
            .AsNoTracking()
            .SingleAsync(candidate =>
                candidate.CompanyId == scenario.CompanyId
                && candidate.UserId == scenario.CreatorId);
        Assert.Equal("Visit report submitted", notification.Title);
        Assert.Equal(
            $"Visit report {report.Id} was submitted for review.",
            notification.Message);
        Assert.Equal("system", notification.Category);
        Assert.False(notification.IsRead);
    }

    [Fact]
    public async Task ReportNotificationIsNotDisabledByTaskNotificationPreference()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using (var preferenceDb = scenario.CreateDbContext())
        {
            preferenceDb.CompanyPreferences.Add(new CompanyPreference
            {
                CompanyId = scenario.CompanyId,
                UserId = scenario.CreatorId,
                Language = "English",
                ReportFormat = "PDF",
                EmailNotifications = true,
                TaskNotifications = false,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            });
            await preferenceDb.SaveChangesAsync();
        }

        var started = await StartVisitAsync(scenario, "report-notification-start");
        var response = AssertCreated(await SubmitAsync(
            scenario,
            started.VisitId,
            "report-notification",
            new SubmitVisitReportRequest("Visit summary", null, null)));

        await using var db = scenario.CreateDbContext();
        var notification = await db.CompanyNotifications
            .AsNoTracking()
            .SingleAsync(candidate =>
                candidate.CompanyId == scenario.CompanyId
                && candidate.UserId == scenario.CreatorId);
        Assert.Equal("Visit report submitted", notification.Title);
        Assert.Equal(
            $"Visit report {response.ReportId} was submitted for review.",
            notification.Message);
        Assert.Equal("system", notification.Category);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingOrBlankSummaryReturnsBadRequest(string? summary)
    {
        await using var scenario = await VisitStartScenario.CreateAsync();

        var result = await scenario.SubmitVisitReportAsync(
            scenario.TaskId,
            new SubmitVisitReportRequest(summary, null, null),
            "invalid-summary");

        AssertBadRequest(result, "INVALID_REPORT_SUMMARY");
    }

    [Fact]
    public async Task OverlengthSummaryReturnsBadRequest()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();

        var result = await scenario.SubmitVisitReportAsync(
            scenario.TaskId,
            new SubmitVisitReportRequest(new string('s', 2001), null, null),
            "long-summary");

        AssertBadRequest(result, "INVALID_REPORT_SUMMARY");
    }

    [Fact]
    public async Task OverlengthNotesReturnsBadRequest()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();

        var result = await scenario.SubmitVisitReportAsync(
            scenario.TaskId,
            new SubmitVisitReportRequest("Summary", new string('n', 4001), null),
            "long-notes");

        AssertBadRequest(result, "INVALID_REPORT_NOTES");
    }

    [Fact]
    public async Task OverlengthNextStepReturnsBadRequest()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();

        var result = await scenario.SubmitVisitReportAsync(
            scenario.TaskId,
            new SubmitVisitReportRequest("Summary", null, new string('n', 1001)),
            "long-next-step");

        AssertBadRequest(result, "INVALID_REPORT_NEXT_STEP");
    }

    [Fact]
    public async Task BlankOptionalFieldsAreNormalizedToNull()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-blank-optionals-start");

        var response = AssertCreated(await SubmitAsync(
            scenario,
            started.VisitId,
            "report-blank-optionals",
            new SubmitVisitReportRequest("Summary", " \t ", "  ")));

        Assert.Null(response.Notes);
        Assert.Null(response.NextStep);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task InvalidIdempotencyKeyReturnsBadRequest(string? key)
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, $"key-validation-{Guid.NewGuid():N}");

        var result = await SubmitAsync(
            scenario,
            started.VisitId,
            key,
            new SubmitVisitReportRequest("Summary", null, null));

        AssertBadRequest(result, "INVALID_IDEMPOTENCY_KEY");
    }

    [Fact]
    public async Task IdempotencyKeyLongerThan100CharactersReturnsBadRequest()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "key-validation-long");

        var result = await SubmitAsync(
            scenario,
            started.VisitId,
            new string('k', 101),
            new SubmitVisitReportRequest("Summary", null, null));

        AssertBadRequest(result, "INVALID_IDEMPOTENCY_KEY");
    }

    [Fact]
    public async Task MissingAndForeignVisitsReturnTheSameNotFoundResponse()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var foreignVisitId = await scenario.CreateForeignVisitAsync();
        var request = new SubmitVisitReportRequest("Summary", null, null);

        var missing = await SubmitAsync(scenario, 999999, "missing-visit", request);
        var foreign = await SubmitAsync(scenario, foreignVisitId, "foreign-visit", request);

        var missingResult = Assert.IsType<NotFoundObjectResult>(missing);
        var foreignResult = Assert.IsType<NotFoundObjectResult>(foreign);
        Assert.Equal(StatusCodes.Status404NotFound, missingResult.StatusCode);
        Assert.Equal(StatusCodes.Status404NotFound, foreignResult.StatusCode);
        Assert.Equal(
            Assert.IsType<ApiErrorResponse>(missingResult.Value),
            Assert.IsType<ApiErrorResponse>(foreignResult.Value));
    }

    [Fact]
    public async Task AbandonedVisitCannotReceiveAReport()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-abandoned-start");
        await scenario.SetVisitStatusAsync("Abandoned");

        var result = await SubmitAsync(
            scenario,
            started.VisitId,
            "report-abandoned",
            new SubmitVisitReportRequest("Summary", null, null));

        AssertConflict(result, "VISIT_ABANDONED");
    }

    [Fact]
    public async Task RevisionRequestAllowsNewImmutableVersionWithoutChangingVisitCompletion()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-revision-start");
        var firstResponse = AssertCreated(await SubmitAsync(
            scenario,
            started.VisitId,
            "report-version-one",
            new SubmitVisitReportRequest("Original summary", "Original notes", "Original step")));
        var completedAtUtc = await scenario.GetVisitCompletedAtUtcAsync(started.VisitId);

        await scenario.SetLatestReportStatusAsync(started.VisitId, "RevisionRequested");

        var secondResponse = AssertCreated(await SubmitAsync(
            scenario,
            started.VisitId,
            "report-version-two",
            new SubmitVisitReportRequest("Revised summary", null, "Revised step")));

        Assert.Equal(2, secondResponse.VersionNumber);
        Assert.Equal("PendingReview", secondResponse.Status);
        await using var db = scenario.CreateDbContext();
        var reports = await db.VisitReports
            .Where(candidate => candidate.CompanyId == scenario.CompanyId
                && candidate.VisitId == started.VisitId)
            .OrderBy(candidate => candidate.VersionNumber)
            .ToListAsync();
        Assert.Equal(2, reports.Count);
        Assert.Equal(1, reports[0].VersionNumber);
        Assert.Equal("RevisionRequested", reports[0].Status);
        Assert.Equal("Original summary", reports[0].Summary);
        Assert.Equal("Original notes", reports[0].Notes);
        Assert.Equal("Original step", reports[0].NextStep);
        PostgreSqlTestAssertions.EqualTimestamp(
            firstResponse.SubmittedAtUtc,
            reports[0].SubmittedAtUtc);
        Assert.Equal(2, reports[1].VersionNumber);
        Assert.Equal("Revised summary", reports[1].Summary);
        Assert.Null(reports[1].Notes);
        Assert.Equal("Revised step", reports[1].NextStep);

        var visit = await db.Visits.SingleAsync(candidate => candidate.Id == started.VisitId);
        Assert.Equal("Completed", visit.Status);
        Assert.Equal(completedAtUtc, visit.CompletedAtUtc);
    }

    [Theory]
    [InlineData("PendingReview")]
    [InlineData("Approved")]
    public async Task PendingOrApprovedLatestReportRejectsAnotherSubmission(string status)
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, $"report-final-{status}");
        await SubmitAsync(
            scenario,
            started.VisitId,
            $"report-first-{status}",
            new SubmitVisitReportRequest("First summary", null, null));
        if (status == "Approved")
        {
            await scenario.SetLatestReportStatusAsync(started.VisitId, status);
        }

        var result = await SubmitAsync(
            scenario,
            started.VisitId,
            $"report-second-{status}",
            new SubmitVisitReportRequest("Second summary", null, null));

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.NotEmpty(Assert.IsType<ApiErrorResponse>(conflict.Value).Code);
    }

    [Fact]
    public async Task SameIdempotencyKeyAndPayloadReplaysOriginalReceipt()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-replay-start");
        var request = new SubmitVisitReportRequest(
            "  Summary  ",
            "  Notes  ",
            "  Next step  ");

        var first = AssertCreated(await SubmitAsync(
            scenario, started.VisitId, "same-report-key", request));
        await scenario.SetLatestReportStatusAsync(started.VisitId, "RevisionRequested");
        var replay = AssertCreated(await SubmitAsync(
            scenario,
            started.VisitId,
            "same-report-key",
            new SubmitVisitReportRequest("Summary", "Notes", "Next step")));

        Assert.Equal(first with { SubmittedAtUtc = replay.SubmittedAtUtc }, replay);
        PostgreSqlTestAssertions.EqualTimestamp(first.SubmittedAtUtc, replay.SubmittedAtUtc);
        await using var db = scenario.CreateDbContext();
        Assert.Equal(1, await db.VisitReports.CountAsync(
            candidate => candidate.CompanyId == scenario.CompanyId
                && candidate.VisitId == started.VisitId));
        Assert.Equal(1, await db.IdempotencyKeys.CountAsync(
            candidate => candidate.UserId == scenario.RepresentativeId
                && candidate.Operation == "ReportSubmit"
                && candidate.IdempotencyKeyValue == "same-report-key"));
    }

    [Fact]
    public async Task SameIdempotencyKeyWithDifferentContentOrVisitReturnsConflict()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-key-conflict-start");
        var request = new SubmitVisitReportRequest("Summary", null, null);
        await SubmitAsync(scenario, started.VisitId, "reused-report-key", request);

        var differentContent = await SubmitAsync(
            scenario,
            started.VisitId,
            "reused-report-key",
            new SubmitVisitReportRequest("Different summary", null, null));
        var differentVisit = await SubmitAsync(
            scenario,
            started.VisitId + 100000,
            "reused-report-key",
            request);

        AssertConflict(differentContent, "IDEMPOTENCY_KEY_REUSED");
        AssertConflict(differentVisit, "IDEMPOTENCY_KEY_REUSED");
    }

    [Fact]
    public async Task ConcurrentSameKeySubmissionsCreateOneReportAndReplay()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-concurrent-same-key-start");
        var request = new SubmitVisitReportRequest("Summary", null, "Next step");

        var results = await Task.WhenAll(
            SubmitAsync(scenario, started.VisitId, "concurrent-report-key", request),
            SubmitAsync(scenario, started.VisitId, "concurrent-report-key", request));

        var receipts = results.Select(AssertCreated).ToArray();
        Assert.Equal(
            receipts[0] with { SubmittedAtUtc = receipts[1].SubmittedAtUtc },
            receipts[1]);
        PostgreSqlTestAssertions.EqualTimestamp(
            receipts[0].SubmittedAtUtc,
            receipts[1].SubmittedAtUtc);
        await using var db = scenario.CreateDbContext();
        Assert.Equal(1, await db.VisitReports.CountAsync(
            candidate => candidate.CompanyId == scenario.CompanyId
                && candidate.VisitId == started.VisitId));
        Assert.Equal(1, await db.IdempotencyKeys.CountAsync(
            candidate => candidate.UserId == scenario.RepresentativeId
                && candidate.Operation == "ReportSubmit"
                && candidate.IdempotencyKeyValue == "concurrent-report-key"));
    }

    [Fact]
    public async Task ConcurrentDifferentKeysDoNotCreateDuplicatePendingVersions()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var started = await StartVisitAsync(scenario, "report-concurrent-different-start");
        var request = new SubmitVisitReportRequest("Summary", null, null);

        var results = await Task.WhenAll(
            SubmitAsync(scenario, started.VisitId, "concurrent-report-one", request),
            SubmitAsync(scenario, started.VisitId, "concurrent-report-two", request));

        Assert.Single(results, result =>
            result is ObjectResult { StatusCode: StatusCodes.Status201Created });
        Assert.Single(results, result => result is ConflictObjectResult);
        await using var db = scenario.CreateDbContext();
        Assert.Equal(1, await db.VisitReports.CountAsync(
            candidate => candidate.CompanyId == scenario.CompanyId
                && candidate.VisitId == started.VisitId));
        Assert.Equal(1, await db.IdempotencyKeys.CountAsync(
            candidate => candidate.UserId == scenario.RepresentativeId
                && candidate.Operation == "ReportSubmit"));
    }

    private static async Task<StartVisitResponse> StartVisitAsync(
        VisitStartScenario scenario,
        string idempotencyKey)
    {
        var result = await scenario.StartVisitAsync(idempotencyKey);
        return Assert.IsType<StartVisitResponse>(
            Assert.IsType<ObjectResult>(result).Value);
    }

    private static async Task<IActionResult> SubmitAsync(
        VisitStartScenario scenario,
        int visitId,
        string? idempotencyKey,
        SubmitVisitReportRequest? request) =>
        await scenario.SubmitVisitReportAsync(visitId, request, idempotencyKey);

    private static SubmitVisitReportResponse AssertCreated(IActionResult result)
    {
        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status201Created, response.StatusCode);
        return Assert.IsType<SubmitVisitReportResponse>(response.Value);
    }

    private static void AssertBadRequest(IActionResult result, string errorCode)
    {
        var response = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, response.StatusCode);
        Assert.Equal(errorCode, Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    private static void AssertConflict(IActionResult result, string errorCode)
    {
        var response = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, response.StatusCode);
        Assert.Equal(errorCode, Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }
}
