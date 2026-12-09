namespace AI.Agent.ConsoleApp
{
    // Persistent conversation state across multiple Run calls.
    public class Session
    {
        public required string SessionId { get; set; }
        public string? UserId { get; set; }
        public List<Event> Events { get; set; } = new List<Event>();
        public Dictionary<string, object?> State { get; set; } = new Dictionary<string, object?>();
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }

    public abstract class BaseSessionManager
    {
        public abstract Task<Session> Create(string sessionId, string? userId = null);

        public abstract Task<Session?> Get(string sessionId);

        public abstract Task Save(Session session);

        public async Task<Session> GetOrCreate(string sessionId, string? userId = null)
        {
            Session? session = await Get(sessionId);
            if (session is null)
            {
                session = await Create(sessionId, userId);
            }

            return session;
        }
    }

    // In-memory session storage for development and testing.
    public class InMemorySessionManager : BaseSessionManager
    {
        private readonly Dictionary<string, Session> _sessions = new Dictionary<string, Session>();

        public override Task<Session> Create(string sessionId, string? userId = null)
        {
            if (_sessions.ContainsKey(sessionId))
            {
                throw new ArgumentException($"Session {sessionId} already exists", nameof(sessionId));
            }

            Session session = new Session
            {
                SessionId = sessionId,
                UserId = userId
            };
            _sessions[sessionId] = session;
            return Task.FromResult(session);
        }

        public override Task<Session?> Get(string sessionId)
        {
            _sessions.TryGetValue(sessionId, out Session? session);
            return Task.FromResult(session);
        }

        public override Task Save(Session session)
        {
            _sessions[session.SessionId] = session;
            return Task.CompletedTask;
        }
    }
}
