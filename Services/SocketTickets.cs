using System.Security.Cryptography;

namespace RemoteDeck;

public sealed class SocketTickets(PairingService pairing)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Ticket> _tickets = new(StringComparer.Ordinal);

    public string? Issue(PairedDevice device, Guid? session, Guid? replacesController)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var entry in _tickets.Where(entry => entry.Value.Expires <= now).ToArray())
                _tickets.Remove(entry.Key);
            if (_tickets.Count >= 128) return null;
            var protocol = "rd-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            _tickets.Add(protocol, new Ticket(device, session, replacesController, now.AddSeconds(20)));
            return protocol;
        }
    }

    public SocketAuthorization? Authorize(HttpContext context, Guid? session)
    {
        var requested = context.WebSockets.WebSocketRequestedProtocols;
        if (requested.Count == 0)
        {
            var device = pairing.GetDevice(context.Request.Cookies["rd_token"]);
            return device is null ? null : new SocketAuthorization(device);
        }
        if (requested.Count != 1) return null;

        var protocol = requested[0];
        Ticket? ticket;
        lock (_gate)
        {
            if (!_tickets.TryGetValue(protocol, out ticket) ||
                ticket.Session != session || ticket.Expires <= DateTimeOffset.UtcNow)
                return null;
            _tickets.Remove(protocol);
        }
        return pairing.HasDevice(ticket.Device.Id)
            ? new SocketAuthorization(ticket.Device, protocol, ticket.ReplacesController)
            : null;
    }

    private sealed record Ticket(PairedDevice Device, Guid? Session, Guid? ReplacesController, DateTimeOffset Expires);
}

public sealed record SocketAuthorization(PairedDevice Device, string? Protocol = null, Guid? ReplacesController = null);
