using DummyRedis.Protocol;

namespace DummyRedis.Server;

/// <summary>Pub/Sub registry. All methods must be called under <see cref="RedisServer.Lock"/>.</summary>
public sealed class PubSubHub(RedisServer server)
{
    public Dictionary<string, HashSet<Client>> Channels { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<Client>> Patterns { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, HashSet<Client>> ShardChannels { get; } = new(StringComparer.Ordinal);

    /// <summary>Delivers a message to channel and pattern subscribers. Returns the number of receivers.</summary>
    public int Publish(string channel, string message)
    {
        int count = 0;
        if (Channels.TryGetValue(channel, out var subs))
        {
            foreach (var c in subs)
            {
                c.SendPush(R.Bulk("message"), R.Bulk(channel), R.Bulk(message));
                count++;
            }
        }
        foreach (var (pattern, psubs) in Patterns)
        {
            if (!RStr.GlobMatch(pattern, channel)) continue;
            foreach (var c in psubs)
            {
                c.SendPush(R.Bulk("pmessage"), R.Bulk(pattern), R.Bulk(channel), R.Bulk(message));
                count++;
            }
        }
        server.Stats.PubSubMessages++;
        return count;
    }

    public int SPublish(string channel, string message)
    {
        int count = 0;
        if (ShardChannels.TryGetValue(channel, out var subs))
        {
            foreach (var c in subs)
            {
                c.SendPush(R.Bulk("smessage"), R.Bulk(channel), R.Bulk(message));
                count++;
            }
        }
        return count;
    }

    public bool Subscribe(Client c, string channel) => Add(Channels, c.Channels, c, channel);
    public bool Unsubscribe(Client c, string channel) => Remove(Channels, c.Channels, c, channel);
    public bool PSubscribe(Client c, string pattern) => Add(Patterns, c.Patterns, c, pattern);
    public bool PUnsubscribe(Client c, string pattern) => Remove(Patterns, c.Patterns, c, pattern);
    public bool SSubscribe(Client c, string channel) => Add(ShardChannels, c.ShardChannels, c, channel);
    public bool SUnsubscribe(Client c, string channel) => Remove(ShardChannels, c.ShardChannels, c, channel);

    public void UnsubscribeAll(Client c)
    {
        foreach (var ch in c.Channels.ToList()) Unsubscribe(c, ch);
        foreach (var p in c.Patterns.ToList()) PUnsubscribe(c, p);
        foreach (var s in c.ShardChannels.ToList()) SUnsubscribe(c, s);
    }

    private static bool Add(Dictionary<string, HashSet<Client>> map, HashSet<string> own, Client c, string name)
    {
        if (!own.Add(name)) return false;
        if (!map.TryGetValue(name, out var set)) map[name] = set = new HashSet<Client>();
        set.Add(c);
        return true;
    }

    private static bool Remove(Dictionary<string, HashSet<Client>> map, HashSet<string> own, Client c, string name)
    {
        if (!own.Remove(name)) return false;
        if (map.TryGetValue(name, out var set))
        {
            set.Remove(c);
            if (set.Count == 0) map.Remove(name);
        }
        return true;
    }
}
