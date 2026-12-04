using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SW.PC.API.Backend.Authorization;
using SW.PC.API.Backend.Data;
using SW.PC.API.Backend.Models;
using Xunit;

namespace SW.PC.API.Backend.Tests.Authorization;

/// <summary>
/// 🔒 El token de una sesión cerrada deja de valer en la API aunque no haya caducado.
/// </summary>
public sealed class SessionRevocationCheckerTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"session-closed-{Guid.NewGuid():N}.db");
    private DateTime _now = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);
    private readonly SessionRevocationChecker _checker;

    public SessionRevocationCheckerTests()
    {
        _checker = new SessionRevocationChecker(NullLogger<SessionRevocationChecker>.Instance, () => _now);
        using var db = AquafrischDbContextFactory.Create(_dbPath);
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch { /* fichero temporal */ }
    }

    private void AddSession(string token, bool revoked)
    {
        using var db = AquafrischDbContextFactory.Create(_dbPath);
        var user = new User { Username = "u-" + Guid.NewGuid().ToString("N"), PasswordHash = "x" };
        db.Users.Add(user);
        db.UserSessions.Add(new UserSession
        {
            User = user,
            Token = token,
            ExpiresAt = DateTime.Now.AddHours(1),
            IsRevoked = revoked
        });
        db.SaveChanges();
    }

    private void Revoke(string token)
    {
        using var db = AquafrischDbContextFactory.Create(_dbPath);
        db.UserSessions.Single(s => s.Token == token).IsRevoked = true;
        db.SaveChanges();
    }

    private HttpContext Request(string? token, string path = "/api/users", string method = "GET")
    {
        var factory = new Mock<IProjectDbContextFactory>();
        factory.Setup(f => f.CreateDbContext()).Returns(() => AquafrischDbContextFactory.Create(_dbPath));
        factory.Setup(f => f.GetCurrentDatabasePath()).Returns(_dbPath);

        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton(factory.Object).BuildServiceProvider()
        };
        http.Request.Method = method;
        http.Request.Path = path;
        if (token != null) http.Request.Headers.Authorization = $"Bearer {token}";
        return http;
    }

    [Fact]
    public async Task OpenSession_IsAccepted_AndClosedSession_IsNot()
    {
        AddSession("abierta", revoked: false);
        AddSession("cerrada", revoked: true);

        Assert.False(await _checker.IsSessionClosedAsync(Request("abierta")));
        Assert.True(await _checker.IsSessionClosedAsync(Request("cerrada")));
    }

    [Fact]
    public async Task SessionClosedLater_IsRejectedOnceTheShortMemoryExpires()
    {
        AddSession("t1", revoked: false);
        Assert.False(await _checker.IsSessionClosedAsync(Request("t1")));

        Revoke("t1");
        _now = _now.AddSeconds(5);
        Assert.False(await _checker.IsSessionClosedAsync(Request("t1"))); // aún recordada como abierta

        _now = _now.AddSeconds(10);
        Assert.True(await _checker.IsSessionClosedAsync(Request("t1")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("no-esta-en-esta-base-de-datos")]
    public async Task RequestWithoutToken_OrWithASessionOfAnotherProject_IsNotTreatedAsClosed(string? token)
    {
        Assert.False(await _checker.IsSessionClosedAsync(Request(token)));
    }

    [Fact]
    public async Task StoppingManualModeElements_IsAcceptedEvenWithAClosedSession()
    {
        AddSession("cerrada", revoked: true);

        Assert.False(await _checker.IsSessionClosedAsync(Request("cerrada", "/api/manual-mode/deactivate-all", "POST")));
        Assert.True(await _checker.IsSessionClosedAsync(Request("cerrada", "/api/manual-mode/toggle", "POST")));
    }

    [Fact]
    public async Task HubConnection_TakesTheTokenFromTheQueryString()
    {
        AddSession("cerrada", revoked: true);
        var http = Request(null, "/hubs/scada");
        http.Request.QueryString = new QueryString("?access_token=cerrada");

        Assert.True(await _checker.IsSessionClosedAsync(http));
    }
}
