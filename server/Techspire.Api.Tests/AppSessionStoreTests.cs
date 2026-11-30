using System.Security.Claims;
using Techspire.Api;

namespace Techspire.Api.Tests;

public class AppSessionStoreTests
{
    [Fact]
    public void ActivityExtendsSessionButIdleTimeoutIsThirtyMinutes()
    {
        var clock = new ManualTimeProvider();
        var store = new AppSessionStore(clock);
        var user = CreateUser("object-1");
        var sessionId = store.Start(user);

        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.True(store.TryTouch(sessionId, user));

        clock.Advance(TimeSpan.FromMinutes(29));
        Assert.True(store.TryTouch(sessionId, user));

        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.False(store.TryTouch(sessionId, user));
    }

    [Fact]
    public void SessionCannotBeUsedByAnotherEntraIdentity()
    {
        var store = new AppSessionStore(new ManualTimeProvider());
        var owner = CreateUser("object-1");
        var otherUser = CreateUser("object-2");
        var sessionId = store.Start(owner);

        Assert.False(store.TryTouch(sessionId, otherUser));
        Assert.True(store.TryTouch(sessionId, owner));
    }

    private static ClaimsPrincipal CreateUser(string objectId) => new(
        new ClaimsIdentity(
        [
            new Claim("tid", "tenant-1"),
            new Claim("oid", objectId),
        ], "test"));

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => timestamp;

        public void Advance(TimeSpan amount) => timestamp += amount.Ticks;
    }
}
