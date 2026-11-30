using System.Security.Claims;
using System.Security.Cryptography;

namespace Techspire.Api;

public sealed class AppSessionStore(TimeProvider timeProvider)
{
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    private readonly Dictionary<string, AppSession> sessions = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public string Start(ClaimsPrincipal user)
    {
        var subject = GetSubject(user);
        var sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        lock (gate)
        {
            var now = timeProvider.GetTimestamp();
            foreach (var expiredId in sessions
                .Where(entry => timeProvider.GetElapsedTime(entry.Value.LastActivity, now) >= IdleTimeout)
                .Select(entry => entry.Key)
                .ToArray())
            {
                sessions.Remove(expiredId);
            }

            sessions[sessionId] = new AppSession(subject, now);
        }

        return sessionId;
    }

    public bool TryTouch(string sessionId, ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !TryGetSubject(user, out var subject))
        {
            return false;
        }

        lock (gate)
        {
            if (!sessions.TryGetValue(sessionId, out var session) ||
                !string.Equals(session.Subject, subject, StringComparison.Ordinal))
            {
                return false;
            }

            var now = timeProvider.GetTimestamp();
            if (timeProvider.GetElapsedTime(session.LastActivity, now) >= IdleTimeout)
            {
                sessions.Remove(sessionId);
                return false;
            }

            sessions[sessionId] = session with { LastActivity = now };
            return true;
        }
    }

    public void End(string sessionId, ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !TryGetSubject(user, out var subject))
        {
            return;
        }

        lock (gate)
        {
            if (sessions.TryGetValue(sessionId, out var session) &&
                string.Equals(session.Subject, subject, StringComparison.Ordinal))
            {
                sessions.Remove(sessionId);
            }
        }
    }

    private static string GetSubject(ClaimsPrincipal user)
    {
        if (!TryGetSubject(user, out var subject))
        {
            throw new InvalidOperationException("The authenticated Entra identity is missing tenant or object ID claims.");
        }

        return subject;
    }

    private static bool TryGetSubject(ClaimsPrincipal user, out string subject)
    {
        var tenantId = user.FindFirst("tid")?.Value;
        var objectId = user.FindFirst("oid")?.Value;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId))
        {
            subject = string.Empty;
            return false;
        }

        subject = $"{tenantId}:{objectId}";
        return true;
    }

    private sealed record AppSession(string Subject, long LastActivity);
}
