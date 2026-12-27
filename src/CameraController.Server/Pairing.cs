using System.Security.Cryptography;

namespace CameraController.Server;

// Only the browser that created a request knows its random polling ticket.
// The human-readable code is useful exclusively on the local approval pipe.
sealed class Pairing(TimeProvider clock)
{
    public record Challenge(string Code, string Ticket, int ExpiresInSeconds);
    public enum Status { Waiting, Approved, Owner, Expired }
    sealed record Request(string Code, long Started)
    {
        public bool Approved { get; set; }
        public bool Owner { get; set; }
    }

    const int Lifetime = 300;
    readonly Lock gate = new();
    readonly Dictionary<string, Request> pending = [];

    bool Expired(Request request) => clock.GetElapsedTime(request.Started) >= TimeSpan.FromSeconds(Lifetime);

    public Challenge? Start()
    {
        lock (gate)
        {
            foreach (var (key, request) in pending)
                if (Expired(request)) pending.Remove(key);
            if (pending.Count >= 128) return null;

            string code;
            do code = RandomNumberGenerator.GetInt32(1000000).ToString("D6");
            while (pending.Values.Any(r => r.Code == code));
            var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            pending.Add(ticket, new(code, clock.GetTimestamp()));
            return new(code, ticket, Lifetime);
        }
    }

    public bool Approve(string code, bool owner = false)
    {
        lock (gate)
        {
            var request = pending.Values.FirstOrDefault(r => r.Code == code);
            if (request == null || request.Approved || Expired(request)) return false;
            request.Approved = true;
            request.Owner = owner;
            return true;
        }
    }

    public Status Poll(string? ticket)
    {
        lock (gate)
        {
            if (ticket?.Length != 64 || !pending.TryGetValue(ticket, out var request)) return Status.Expired;
            if (Expired(request))
            {
                pending.Remove(ticket);
                return Status.Expired;
            }
            if (!request.Approved) return Status.Waiting;
            pending.Remove(ticket);
            return request.Owner ? Status.Owner : Status.Approved;
        }
    }
}
