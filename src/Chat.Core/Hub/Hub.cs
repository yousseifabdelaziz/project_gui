using System.Text.Json.Nodes;
using Chat.Core.Logging;

namespace Chat.Core.Hub;

/// <summary>
/// Registry of connected sessions plus an ordered broadcast primitive.
/// Sequence assignment and enqueueing happen under the same lock, so every
/// authenticated recipient observes broadcasts in the same order.
/// </summary>
public class Hub
{
    private readonly object _gate = new();
    private readonly Dictionary<int, IClientSession> _sessions = new();
    private readonly Dictionary<string, IClientSession> _usernames = new();
    private long _seq;

    public bool Add(IClientSession session, int? maxClients = null)
    {
        lock (_gate)
        {
            if (maxClients is not null && _sessions.Count >= maxClients.Value)
            {
                return false;
            }
            _sessions[session.ClientId] = session;
            return true;
        }
    }

    public bool Remove(IClientSession session)
    {
        lock (_gate)
        {
            bool removed = _sessions.Remove(session.ClientId);
            if (session.Username is not null &&
                _usernames.TryGetValue(session.Username, out var owner) &&
                ReferenceEquals(owner, session))
            {
                _usernames.Remove(session.Username);
            }
            return removed;
        }
    }

    /// <summary>
    /// Claim a username for a session.  The check and the claim happen under
    /// one lock, so two clients cannot both win.
    /// </summary>
    public virtual bool RegisterUsername(IClientSession session, string username)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.ClientId, out var stored) ||
                !ReferenceEquals(stored, session))
            {
                throw new InvalidOperationException("session must be added to the hub first");
            }
            if (_usernames.ContainsKey(username))
            {
                return false;
            }
            _usernames[username] = session;
            session.Username = username;
            return true;
        }
    }

    /// <summary>
    /// Make an authenticated session visible to broadcast fan-out.  The caller
    /// must queue ``welcome`` first, so the first broadcast cannot overtake the
    /// handshake reply.
    /// </summary>
    public void Activate(IClientSession session)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(session.ClientId, out var stored) ||
                !ReferenceEquals(stored, session))
            {
                throw new InvalidOperationException("session must be added to the hub first");
            }
            if (session.Username is null ||
                !_usernames.TryGetValue(session.Username, out var owner) ||
                !ReferenceEquals(owner, session))
            {
                throw new InvalidOperationException("session must register a username first");
            }
            session.Authenticated = true;
        }
    }

    public List<IClientSession> Snapshot()
    {
        lock (_gate)
        {
            return _sessions.Values.ToList();
        }
    }

    public List<string> Usernames()
    {
        lock (_gate)
        {
            return _usernames.Keys.OrderBy(name => name, StringComparer.Ordinal).ToList();
        }
    }

    public int Count()
    {
        lock (_gate)
        {
            return _sessions.Count;
        }
    }

    /// <summary>
    /// Assign a sequence number and enqueue the frame for every authenticated
    /// client.  Slow consumers are collected under the lock and closed after
    /// it is released.
    /// </summary>
    public List<IClientSession> Broadcast(
        JsonObject header,
        byte[]? payload = null,
        IClientSession? exclude = null)
    {
        var slow = new List<IClientSession>();

        lock (_gate)
        {
            _seq++;
            var frame = (JsonObject)header.DeepClone();
            frame["seq"] = _seq;
            foreach (var session in _sessions.Values)
            {
                if (ReferenceEquals(session, exclude) || !session.Authenticated)
                {
                    continue;
                }
                if (!session.TryEnqueueBroadcast(frame, payload))
                {
                    slow.Add(session);
                }
            }
        }

        foreach (var session in slow)
        {
            Log.Warn($"closing slow consumer {session.ClientId} ({session.Username ?? "-"})");
            try
            {
                session.Close("slow consumer");
            }
            catch (Exception ex)
            {
                Log.Exception($"failed to close slow consumer {session.ClientId}", ex);
            }
        }

        return slow;
    }
}
