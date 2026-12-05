using MediTrack.Api.Services;
using Xunit;

namespace MediTrack.Api.Tests;

public sealed class RepresentativeInvitationTokensTests
{
    [Fact]
    public void CreatedTokensAreUniqueAndCarryTheirAccountId()
    {
        var first = RepresentativeInvitationTokens.Create("user-123");
        var second = RepresentativeInvitationTokens.Create("user-123");

        Assert.NotEqual(first, second);
        Assert.True(RepresentativeInvitationTokens.TryGetUserId(first, out var userId));
        Assert.Equal("user-123", userId);
    }

    [Fact]
    public void StoredTokenMatchesOnlyBeforeExpiry()
    {
        var token = RepresentativeInvitationTokens.Create("user-123");
        var now = DateTime.UtcNow;
        var stored = RepresentativeInvitationTokens.Store(token, now.AddMinutes(1));

        Assert.True(RepresentativeInvitationTokens.Matches(
            token,
            stored,
            now,
            out var expiry));
        Assert.True(expiry > now);
        Assert.False(RepresentativeInvitationTokens.Matches(
            token,
            stored,
            now.AddMinutes(2),
            out _));
        Assert.False(RepresentativeInvitationTokens.Matches(
            token + "tampered",
            stored,
            now,
            out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("malformed")]
    [InlineData("user.not-base64!")]
    public void MalformedTokensAreRejected(string? token)
    {
        Assert.False(RepresentativeInvitationTokens.TryGetUserId(token, out _));
    }
}
