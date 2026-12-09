namespace AI.Agent.ConsoleApp
{
    public class ExecutionContext
    {
        private List<Event> _events = new List<Event>();

        public List<Event> Events
        {
            get { return Session?.Events ?? _events; }
        }

        public string ExecutionId { get; set; } = Guid.NewGuid().ToString();
        //public List<Event> Events { get; set; } = new List<Event>();
        public int CurrentStep { get; set; }
        public Dictionary<string, object?>? State { get; set; } = new Dictionary<string, object?>();
        public object? FinalResult { get; set; }
        public Session? Session { get; set; }
        public BaseSessionManager? SessionManager { get; set; }
        public void AddEvent(Event @event) 
        {
            var tEvents = Session!= null ? Session.Events : Events;
            tEvents.Add(@event);

            if(Session != null)
            {
                Session.UpdatedAt = DateTime.Now;
            }
        }
        public Dictionary<string, object?>? GetState()
        {
            return Session != null ? Session.State : State;
        }
        public void IncrementStep()
        {
            CurrentStep++;
        }
    }
}
