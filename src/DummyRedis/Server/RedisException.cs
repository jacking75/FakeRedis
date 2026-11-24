namespace DummyRedis.Server;

/// <summary>Throw from a command handler to reply with an error. Message includes the code, e.g. "ERR syntax error".</summary>
public sealed class RedisException(string message) : Exception(message);

/// <summary>Keyspace notification classes (notify-keyspace-events).</summary>
[Flags]
public enum NotifyFlags
{
    None = 0,
    Keyspace = 1 << 0,   // K
    Keyevent = 1 << 1,   // E
    Generic = 1 << 2,    // g
    String = 1 << 3,     // $
    List = 1 << 4,       // l
    Set = 1 << 5,        // s
    Hash = 1 << 6,       // h
    ZSet = 1 << 7,       // z
    Expired = 1 << 8,    // x
    Evicted = 1 << 9,    // e
    Stream = 1 << 10,    // t
    KeyMiss = 1 << 11,   // m
    Module = 1 << 12,    // d
    New = 1 << 13,       // n
    All = Generic | String | List | Set | Hash | ZSet | Expired | Evicted | Stream | Module, // A
}

public static class NotifyFlagsParser
{
    public static bool TryParse(string s, out NotifyFlags flags)
    {
        flags = NotifyFlags.None;
        foreach (var c in s)
        {
            switch (c)
            {
                case 'A': flags |= NotifyFlags.All; break;
                case 'g': flags |= NotifyFlags.Generic; break;
                case '$': flags |= NotifyFlags.String; break;
                case 'l': flags |= NotifyFlags.List; break;
                case 's': flags |= NotifyFlags.Set; break;
                case 'h': flags |= NotifyFlags.Hash; break;
                case 'z': flags |= NotifyFlags.ZSet; break;
                case 'x': flags |= NotifyFlags.Expired; break;
                case 'e': flags |= NotifyFlags.Evicted; break;
                case 'K': flags |= NotifyFlags.Keyspace; break;
                case 'E': flags |= NotifyFlags.Keyevent; break;
                case 't': flags |= NotifyFlags.Stream; break;
                case 'm': flags |= NotifyFlags.KeyMiss; break;
                case 'd': flags |= NotifyFlags.Module; break;
                case 'n': flags |= NotifyFlags.New; break;
                default: return false;
            }
        }
        return true;
    }

    public static string ToString(NotifyFlags f)
    {
        var sb = new System.Text.StringBuilder();
        if ((f & NotifyFlags.All) == NotifyFlags.All) sb.Append('A');
        else
        {
            if (f.HasFlag(NotifyFlags.Generic)) sb.Append('g');
            if (f.HasFlag(NotifyFlags.String)) sb.Append('$');
            if (f.HasFlag(NotifyFlags.List)) sb.Append('l');
            if (f.HasFlag(NotifyFlags.Set)) sb.Append('s');
            if (f.HasFlag(NotifyFlags.Hash)) sb.Append('h');
            if (f.HasFlag(NotifyFlags.ZSet)) sb.Append('z');
            if (f.HasFlag(NotifyFlags.Expired)) sb.Append('x');
            if (f.HasFlag(NotifyFlags.Evicted)) sb.Append('e');
            if (f.HasFlag(NotifyFlags.Stream)) sb.Append('t');
            if (f.HasFlag(NotifyFlags.Module)) sb.Append('d');
        }
        if (f.HasFlag(NotifyFlags.KeyMiss)) sb.Append('m');
        if (f.HasFlag(NotifyFlags.New)) sb.Append('n');
        if (f.HasFlag(NotifyFlags.Keyspace)) sb.Append('K');
        if (f.HasFlag(NotifyFlags.Keyevent)) sb.Append('E');
        return sb.ToString();
    }
}
