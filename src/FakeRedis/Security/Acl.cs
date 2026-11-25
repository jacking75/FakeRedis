using System.Security.Cryptography;
using System.Text;
using FakeRedis.Commands;
using FakeRedis.Protocol;
using FakeRedis.Server;

namespace FakeRedis.Security;

[Flags]
public enum KeyPerm { None = 0, Read = 1, Write = 2, All = 3 }

/// <summary>
/// One set of permissions (Redis 7 "selector"). The user's root selector holds the top-level rules; extra
/// selectors are written "(...)" in ACL SETUSER. A command is allowed if any selector allows it entirely.
/// Commands are kept as a simple set of allowed full names ("get", "config|get").
/// </summary>
public sealed class AclSelector
{
    public bool AllKeys, AllChannels;
    /// <summary>Set by +@all / allcommands (Redis' "can execute future commands" bit).</summary>
    public bool AllCommands;
    public List<(string Pattern, KeyPerm Perm)> Keys = new();
    public List<string> Channels = new();
    public HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Deprecated first-arg rules: "+select|0".</summary>
    public Dictionary<string, HashSet<string>> FirstArgs = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Command rules in application order, deduplicated ("+get", "-@dangerous", "+select|0").</summary>
    public List<string> Rules = new();

    public AclSelector Clone() => new()
    {
        AllKeys = AllKeys, AllChannels = AllChannels, AllCommands = AllCommands,
        Keys = Keys.ToList(), Channels = Channels.ToList(),
        Allowed = new HashSet<string>(Allowed, StringComparer.OrdinalIgnoreCase),
        FirstArgs = FirstArgs.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value), StringComparer.OrdinalIgnoreCase),
        Rules = Rules.ToList(),
    };
}

public sealed class AclUser
{
    public required string Name { get; init; }
    public bool Enabled;
    public bool NoPass;
    public bool SanitizePayload = true;
    public bool SkipSanitizePayload;
    /// <summary>SHA-256 hex digests, insertion order.</summary>
    public List<string> Passwords = new();
    public AclSelector Root = new();
    public List<AclSelector> Selectors = new();

    public AclUser Clone() => new()
    {
        Name = Name, Enabled = Enabled, NoPass = NoPass, SanitizePayload = SanitizePayload, SkipSanitizePayload = SkipSanitizePayload,
        Passwords = Passwords.ToList(), Root = Root.Clone(), Selectors = Selectors.Select(s => s.Clone()).ToList(),
    };

    public IEnumerable<AclSelector> AllSelectors => Selectors.Prepend(Root);

    public List<string> FlagNames()
    {
        var f = new List<string> { Enabled ? "on" : "off" };
        if (NoPass) f.Add("nopass");
        if (SkipSanitizePayload) f.Add("skip-sanitize-payload");
        if (SanitizePayload) f.Add("sanitize-payload");
        return f;
    }
}

public sealed class AclLogEntry
{
    public long Count = 1;
    public required string Reason, Context, Object, Username;
    public long CreatedMs, UpdatedMs, EntryId;
    public string ClientInfo = "";
}

public enum AclDenial { Ok = 0, Command = 1, Key = 2, Auth = 3, Channel = 4 }

/// <summary>Users, rules, permission checks and the ACL log for one server instance.</summary>
public sealed class AclStore
{
    public static readonly string[] Categories =
    [
        "keyspace", "read", "write", "set", "sortedset", "list", "hash", "string", "bitmap", "hyperloglog", "geo", "stream",
        "pubsub", "admin", "fast", "slow", "blocking", "dangerous", "connection", "transaction", "scripting",
        // Redis 8 module categories (order after "scripting" is an assumption)
        "search", "json", "timeseries", "bloom", "cuckoo", "topk", "cms", "tdigest",
    ];

    public RedisServer Server { get; }
    public SortedDictionary<string, AclUser> Users { get; } = new(StringComparer.Ordinal);
    public List<AclLogEntry> Log { get; } = new();
    private long _nextEntryId;
    public long DeniedAuth, DeniedCmd, DeniedKey, DeniedChannel;

    public AclStore(RedisServer server)
    {
        Server = server;
        Users["default"] = CreateDefaultUser();
    }

    public AclUser DefaultUser => Users["default"];

    public AclUser CreateDefaultUser()
    {
        var u = NewUser("default");
        foreach (var op in new[] { "+@all", "allkeys", "allchannels", "on", "nopass" }) SetUser(u, op);
        return u;
    }

    /// <summary>A fresh user as created by ACL SETUSER: off, sanitize-payload, no permissions.</summary>
    public AclUser NewUser(string name)
    {
        var u = new AclUser { Name = name };
        u.Root.AllChannels = Server.Config.Get("acl-pubsub-default") == "allchannels";
        return u;
    }

    private IEnumerable<CommandInfo> AllCommands => Server.Commands.AllIncludingSubcommands();

    public static string HashPassword(string pass) => Convert.ToHexString(SHA256.HashData(RStr.ToBytes(pass))).ToLowerInvariant();

    public bool CheckPassword(string user, string pass)
    {
        if (!Users.TryGetValue(user, out var u) || !u.Enabled) return false;
        return u.NoPass || u.Passwords.Contains(HashPassword(pass));
    }

    // ------------------------------------------------------------------ rules

    /// <summary>Error messages used in "ERR Error in ACL SETUSER modifier '...': msg".</summary>
    public static class Msg
    {
        public const string Unknown = "Unknown command or category name in ACL";
        public const string Syntax = "Syntax error";
        public const string KeysAfterAll = "Adding a pattern after the * pattern (or the 'allkeys' flag) is not valid and does not have any effect. Try 'resetkeys' to start with an empty list of patterns";
        public const string ChannelsAfterAll = "Adding a pattern after the * pattern (or the 'allchannels' flag) is not valid and does not have any effect. Try 'resetchannels' to start with an empty list of channels";
        public const string NoSuchPassword = "The password you are trying to remove from the user does not exist";
        public const string BadHash = "The password hash must be exactly 64 characters and contain only lowercase hexadecimal characters";
        public const string FirstArgOfSub = "Allowing first-arg of a subcommand is not supported";
    }

    /// <summary>Applies one rule to a user. Returns an error message (without prefix) or null.</summary>
    public string? SetUser(AclUser u, string op)
    {
        if (op.Length == 0) return null;
        var lower = op.ToLowerInvariant();
        switch (lower)
        {
            case "on": u.Enabled = true; return null;
            case "off": u.Enabled = false; return null;
            case "skip-sanitize-payload": u.SkipSanitizePayload = true; u.SanitizePayload = false; return null;
            case "sanitize-payload": u.SkipSanitizePayload = false; u.SanitizePayload = true; return null;
            case "nopass": u.NoPass = true; u.Passwords.Clear(); return null;
            case "resetpass": u.NoPass = false; u.Passwords.Clear(); return null;
            case "clearselectors": u.Selectors.Clear(); return null;
            case "reset":
                SetUser(u, "resetpass"); SetUser(u, "resetkeys"); SetUser(u, "resetchannels");
                if (Server.Config.Get("acl-pubsub-default") == "allchannels") SetUser(u, "allchannels");
                SetUser(u, "off"); SetUser(u, "sanitize-payload"); SetUser(u, "clearselectors"); SetUser(u, "-@all");
                return null;
        }
        switch (op[0])
        {
            case '>':
            {
                var h = HashPassword(op[1..]);
                if (!u.Passwords.Contains(h)) u.Passwords.Add(h);
                u.NoPass = false;
                return null;
            }
            case '#':
            {
                var h = op[1..];
                if (!IsValidHash(h)) return Msg.BadHash;
                if (!u.Passwords.Contains(h)) u.Passwords.Add(h);
                u.NoPass = false;
                return null;
            }
            case '<':
                if (!u.Passwords.Remove(HashPassword(op[1..]))) return Msg.NoSuchPassword;
                return null;
            case '!':
            {
                var h = op[1..];
                if (!IsValidHash(h)) return Msg.BadHash;
                if (!u.Passwords.Remove(h)) return Msg.NoSuchPassword;
                return null;
            }
            case '(':
            {
                if (op.Length < 2 || op[^1] != ')') return Msg.Syntax;
                var sel = new AclSelector { AllChannels = Server.Config.Get("acl-pubsub-default") == "allchannels" };
                var parts = RespReader.SplitArgs(op[1..^1]) ?? throw new RedisException("ERR " + Msg.Syntax);
                foreach (var p in parts)
                {
                    var err = SetSelector(sel, p);
                    if (err != null) return err;
                }
                u.Selectors.Add(sel);
                return null;
            }
        }
        return SetSelector(u.Root, op);
    }

    private static bool IsValidHash(string h) => h.Length == 64 && h.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Applies a selector-level rule (keys, channels, commands).</summary>
    public string? SetSelector(AclSelector s, string op)
    {
        var lower = op.ToLowerInvariant();
        switch (lower)
        {
            case "allkeys": s.AllKeys = true; s.Keys.Clear(); return null;
            case "resetkeys": s.AllKeys = false; s.Keys.Clear(); return null;
            case "allchannels": s.AllChannels = true; s.Channels.Clear(); return null;
            case "resetchannels": s.AllChannels = false; s.Channels.Clear(); return null;
            case "allcommands" or "+@all":
                s.AllCommands = true;
                s.Allowed = new HashSet<string>(AllCommands.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
                s.FirstArgs.Clear();
                s.Rules.Clear();
                return null;
            case "nocommands" or "-@all":
                s.AllCommands = false;
                s.Allowed.Clear();
                s.FirstArgs.Clear();
                s.Rules.Clear();
                return null;
        }
        if (op.Length == 0) return Msg.Syntax;
        if (op[0] is '~' or '%')
        {
            if (s.AllKeys) return Msg.KeysAfterAll;
            var perm = KeyPerm.All;
            int offset = 1;
            if (op[0] == '%')
            {
                perm = KeyPerm.None;
                for (; offset < op.Length; offset++)
                {
                    var ch = char.ToUpperInvariant(op[offset]);
                    if (ch == 'R') perm |= KeyPerm.Read;
                    else if (ch == 'W') perm |= KeyPerm.Write;
                    else if (op[offset] == '~') { offset++; break; }
                    else return Msg.Syntax;
                }
                if (perm == KeyPerm.None || offset > op.Length || op[offset - 1] != '~') return Msg.Syntax;
            }
            var pat = op[offset..];
            if (pat == "*" && perm == KeyPerm.All) { s.AllKeys = true; s.Keys.Clear(); return null; }
            int idx = s.Keys.FindIndex(k => k.Pattern == pat);
            if (idx >= 0) s.Keys[idx] = (pat, s.Keys[idx].Perm | perm);
            else s.Keys.Add((pat, perm));
            return null;
        }
        if (op[0] == '&')
        {
            if (s.AllChannels) return Msg.ChannelsAfterAll;
            var pat = op[1..];
            if (pat == "*") { s.AllChannels = true; s.Channels.Clear(); return null; }
            if (!s.Channels.Contains(pat)) s.Channels.Add(pat);
            return null;
        }
        if (op.Length >= 2 && op[0] is '+' or '-' && op[1] == '@')
        {
            var cat = lower[2..];
            if (!Categories.Contains(cat)) return Msg.Unknown;
            bool allow = op[0] == '+';
            foreach (var c in AllCommands.Where(c => c.AclCategories.Contains(cat)))
            {
                if (allow) s.Allowed.Add(c.Name); else s.Allowed.Remove(c.Name);
                s.FirstArgs.Remove(c.Name);
            }
            UpdateRules(s, lower[1..], allow);
            return null;
        }
        if (op[0] is '+' or '-')
        {
            bool allow = op[0] == '+';
            var name = lower[1..];
            int bar = name.LastIndexOf('|');
            if (bar < 0 || !allow)
            {
                var cmd = Server.Commands.FindFull(name);
                if (cmd == null || name.Length == 0) return Msg.Unknown;
                ChangePerm(s, cmd, allow);
                UpdateRules(s, cmd.Name, allow);
                return null;
            }
            var parentName = name[..bar];
            var sub = name[(bar + 1)..];
            var parent = Server.Commands.FindFull(parentName);
            if (parent == null) return Msg.Unknown;
            if (parent.Parent != null) return Msg.FirstArgOfSub;
            if (sub.Length == 0) return Msg.Syntax;
            if (parent.Subcommands.Count > 0)
            {
                var sc = Server.Commands.FindFull(name);
                if (sc == null) return Msg.Unknown;
                ChangePerm(s, sc, true);
            }
            else
            {
                if (!s.FirstArgs.TryGetValue(parent.Name, out var set)) s.FirstArgs[parent.Name] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(sub);
            }
            UpdateRules(s, name, true);
            return null;
        }
        return Msg.Syntax;
    }

    private static void ChangePerm(AclSelector s, CommandInfo cmd, bool allow)
    {
        if (allow) s.Allowed.Add(cmd.Name); else s.Allowed.Remove(cmd.Name);
        s.FirstArgs.Remove(cmd.Name);
        foreach (var sub in cmd.Subcommands.Values)
        {
            if (allow) s.Allowed.Add(sub.Name); else s.Allowed.Remove(sub.Name);
        }
    }

    private static void UpdateRules(AclSelector s, string rule, bool allow)
    {
        s.Rules.RemoveAll(r => r[1..] == rule);
        s.Rules.Add((allow ? "+" : "-") + rule);
    }

    // ------------------------------------------------------------------ description

    public static string DescribeCommands(AclSelector s)
    {
        var sb = new StringBuilder(s.AllCommands ? "+@all" : "-@all");
        foreach (var r in s.Rules) sb.Append(' ').Append(r);
        return sb.ToString();
    }

    public static string PatternString((string Pattern, KeyPerm Perm) k) => k.Perm switch
    {
        KeyPerm.All => "~" + k.Pattern,
        KeyPerm.Read => "%R~" + k.Pattern,
        _ => "%W~" + k.Pattern,
    };

    public static string DescribeKeys(AclSelector s) => s.AllKeys ? "~*" : string.Join(" ", s.Keys.Select(PatternString));
    public static string DescribeChannels(AclSelector s) => s.AllChannels ? "&*" : string.Join(" ", s.Channels.Select(c => "&" + c));

    public static string DescribeSelector(AclSelector s)
    {
        var sb = new StringBuilder();
        if (s.AllKeys) sb.Append("~* ");
        else foreach (var k in s.Keys) sb.Append(PatternString(k)).Append(' ');
        if (s.AllChannels) sb.Append("&* ");
        else
        {
            sb.Append("resetchannels ");
            foreach (var c in s.Channels) sb.Append('&').Append(c).Append(' ');
        }
        sb.Append(DescribeCommands(s));
        return sb.ToString();
    }

    /// <summary>ACL LIST style description (without the "user name " prefix).</summary>
    public static string Describe(AclUser u)
    {
        var sb = new StringBuilder();
        foreach (var f in u.FlagNames()) sb.Append(f).Append(' ');
        foreach (var p in u.Passwords) sb.Append('#').Append(p).Append(' ');
        sb.Append(DescribeSelector(u.Root));
        foreach (var s in u.Selectors) sb.Append(" (").Append(DescribeSelector(s)).Append(')');
        return sb.ToString();
    }

    // ------------------------------------------------------------------ checks

    private static readonly HashSet<string> ChannelCommands = new(StringComparer.OrdinalIgnoreCase)
        { "publish", "spublish", "subscribe", "ssubscribe", "psubscribe" };

    /// <summary>Checks a command against all selectors (Redis ACLCheckAllUserCommandPerm). errObj: key/channel name.</summary>
    public AclDenial Check(AclUser u, CommandInfo cmd, IReadOnlyList<string> args, out string? errObj)
    {
        errObj = null;
        var relevant = AclDenial.Command;
        int lastIdx = 0;
        for (int i = -1; i < u.Selectors.Count; i++) // root selector first, like AllSelectors (no iterator per command)
        {
            var s = i < 0 ? u.Root : u.Selectors[i];
            var r = CheckSelector(s, cmd, args, out var obj, out var idx);
            if (r == AclDenial.Ok) { errObj = null; return AclDenial.Ok; }
            if (r > relevant || (r == relevant && idx > lastIdx))
            {
                relevant = r;
                lastIdx = idx;
                errObj = obj;
            }
            else if (r == relevant && errObj == null) errObj = obj;
        }
        return relevant;
    }

    private static AclDenial CheckSelector(AclSelector s, CommandInfo cmd, IReadOnlyList<string> args, out string? obj, out int idx)
    {
        obj = null;
        idx = 0;
        if (!cmd.HasFlag("no_auth") && !s.Allowed.Contains(cmd.Name))
        {
            bool firstArgOk = cmd.Parent == null && args.Count > 1 && s.FirstArgs.TryGetValue(cmd.Name, out var fa) && fa.Contains(args[1]);
            if (!firstArgOk) return AclDenial.Command;
        }
        if (!s.AllKeys)
        {
            foreach (var pos in cmd.GetKeyPositions(args))
            {
                var key = args[pos];
                // ACLSelectorCheckKey: access -> read, insert/delete/update -> write, neither -> any pattern
                var flags = KeySpec.FlagsAt(cmd, args, pos);
                var need = (flags.Contains("access") ? KeyPerm.Read : 0) | (flags.Any(f => f is "insert" or "delete" or "update") ? KeyPerm.Write : 0);
                if (!s.Keys.Any(k => (k.Perm & need) == need && RStr.GlobMatch(k.Pattern, key)))
                {
                    obj = key;
                    idx = pos;
                    return AclDenial.Key;
                }
            }
        }
        if (!s.AllChannels)
        {
            var root = (cmd.Parent?.Name ?? cmd.Name).ToLowerInvariant();
            if (ChannelCommands.Contains(root))
            {
                bool isPattern = root == "psubscribe";
                int last = root is "publish" or "spublish" ? Math.Min(1, args.Count - 1) : args.Count - 1;
                for (int i = 1; i <= last; i++)
                {
                    if (!ChannelAllowed(s, args[i], isPattern))
                    {
                        obj = args[i];
                        idx = i;
                        return AclDenial.Channel;
                    }
                }
            }
        }
        return AclDenial.Ok;
    }

    public static bool ChannelAllowed(AclSelector s, string channel, bool isPattern)
        => s.AllChannels || s.Channels.Any(p => isPattern ? p == channel : RStr.GlobMatch(p, channel));

    /// <summary>True if any selector allows the channel (used to kill pubsub clients after permission changes).</summary>
    public static bool UserChannelAllowed(AclUser u, string channel, bool isPattern) => u.AllSelectors.Any(s => ChannelAllowed(s, channel, isPattern));

    public static string ErrorMessage(AclDenial d, AclUser u, CommandInfo cmd, string? obj, bool verbose) => d switch
    {
        AclDenial.Command => $"User {u.Name} has no permissions to run the '{cmd.Name}' command",
        AclDenial.Key => verbose ? $"User {u.Name} has no permissions to access the '{obj}' key" : "No permissions to access a key",
        AclDenial.Channel => verbose ? $"User {u.Name} has no permissions to access the '{obj}' channel" : "No permissions to access a channel",
        _ => "",
    };

    // ------------------------------------------------------------------ log

    public void AddLog(Client c, string reason, string context, string obj, string username)
    {
        switch (reason)
        {
            case "auth": DeniedAuth++; break;
            case "command": DeniedCmd++; break;
            case "key": DeniedKey++; break;
            case "channel": DeniedChannel++; break;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var info = c.IsFake ? "" : ConnectionCommands.ClientInfoLine(Server, c);
        var existing = Log.FirstOrDefault(e => e.Reason == reason && e.Context == context && e.Object == obj && e.Username == username && now - e.UpdatedMs < 60000);
        if (existing != null)
        {
            existing.Count++;
            existing.UpdatedMs = now;
            existing.ClientInfo = info;
            Log.Remove(existing);
            Log.Insert(0, existing);
            return;
        }
        Log.Insert(0, new AclLogEntry
        {
            Reason = reason, Context = context, Object = obj, Username = username, CreatedMs = now, UpdatedMs = now,
            EntryId = _nextEntryId++, ClientInfo = info,
        });
        TrimLog();
    }

    public void TrimLog()
    {
        long max = Math.Max(0, Server.Config.GetLong("acllog-max-len"));
        while (Log.Count > max) Log.RemoveAt(Log.Count - 1);
    }

    // ------------------------------------------------------------------ users from config / file

    /// <summary>Builds a user from "user name rule rule..." tokens. Returns error text or null.</summary>
    public string? ParseUserLine(IReadOnlyList<string> parts, out AclUser? user)
    {
        user = null;
        if (parts.Count < 2 || !parts[0].Equals("user", StringComparison.OrdinalIgnoreCase)) return "line should start with user keyword";
        var u = NewUser(parts[1]);
        var rules = MergeSelectorArgs(parts.Skip(2).ToList(), out var mergeErr);
        if (rules == null) return mergeErr;
        foreach (var r in rules)
        {
            var err = SetUser(u, r);
            if (err != null) return $"Error in user declaration '{parts[1]}': {err}";
        }
        user = u;
        return null;
    }

    /// <summary>Joins "(...)" selector args split across several arguments. Returns null on unmatched parenthesis.</summary>
    public static List<string>? MergeSelectorArgs(IReadOnlyList<string> args, out string? error)
    {
        error = null;
        var res = new List<string>();
        StringBuilder? acc = null;
        foreach (var a in args)
        {
            if (acc == null)
            {
                if (a.StartsWith('(') && !a.EndsWith(')')) acc = new StringBuilder(a);
                else res.Add(a);
            }
            else
            {
                acc.Append(' ').Append(a);
                if (a.EndsWith(')')) { res.Add(acc.ToString()); acc = null; }
            }
        }
        if (acc != null)
        {
            error = $"Unmatched parenthesis in acl selector starting at '{acc}'.";
            return null;
        }
        return res;
    }
}
