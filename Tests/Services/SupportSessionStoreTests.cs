using SW.PC.API.Backend.Services;
using Xunit;

namespace SW.PC.API.Backend.Tests.Services;

public class SupportSessionStoreTests
{
    [Fact]
    public void Session_IsValidUntilItExpires_ThenIsGone()
    {
        var now = new DateTime(2026, 12, 3, 10, 0, 0);
        var store = new SupportSessionStore(() => now);

        var session = store.Create("INST-1", "10.0.0.5", TimeSpan.FromMinutes(30));

        Assert.Equal(session, store.GetValid(session.SessionId));

        now = now.AddMinutes(31);

        Assert.Null(store.GetValid(session.SessionId));
        Assert.False(store.Remove(session.SessionId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("NO-EXISTE")]
    public void UnknownSession_IsNotValid(string? sessionId)
    {
        var store = new SupportSessionStore();
        store.Create("INST-1", "10.0.0.5", TimeSpan.FromMinutes(30));

        Assert.Null(store.GetValid(sessionId));
    }

    [Fact]
    public void RemovedSession_IsNotValid()
    {
        var store = new SupportSessionStore();
        var session = store.Create("INST-1", "10.0.0.5", TimeSpan.FromMinutes(30));

        Assert.True(store.Remove(session.SessionId));
        Assert.Null(store.GetValid(session.SessionId));
    }
}
