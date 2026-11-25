using System.Security.Cryptography;
using System.Text;

namespace FakeRedis.Tests;

public class AclTests : IDisposable
{
    private readonly TestServer _srv;
    private readonly RespClient _c;

    public AclTests()
    {
        _srv = new TestServer();
        _c = _srv.Client();
    }

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    [Fact]
    public void DefaultUser()
    {
        Assert.Equal("[user default on nopass sanitize-payload ~* &* +@all]", _c.Call("ACL", "LIST"));
        Assert.Equal("[default]", _c.Call("ACL", "USERS"));
        Assert.Equal("default", _c.Call("ACL", "WHOAMI"));
        Assert.Equal("[flags, [on, nopass, sanitize-payload], passwords, [], commands, +@all, keys, ~*, channels, &*, selectors, []]",
            _c.Call("ACL", "GETUSER", "default"));
        Assert.Equal("(nil)", _c.Call("ACL", "GETUSER", "nobody"));
        Assert.Equal("-ERR AUTH <password> called without any password configured for the default user. Are you sure your configuration is correct?",
            _c.Call("AUTH", "foo"));
        Assert.Equal("+OK", _c.Call("AUTH", "default", "whatever"));
    }

    [Fact]
    public void GetUserResp3()
    {
        _c.Call("HELLO", "3");
        Assert.Equal("{flags: ~[on, nopass, sanitize-payload], passwords: [], commands: +@all, keys: ~*, channels: &*, selectors: []}",
            _c.Call("ACL", "GETUSER", "default"));
    }

    [Fact]
    public void NewUserDescription()
    {
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "bob"));
        Assert.Equal("[user bob off sanitize-payload resetchannels -@all, user default on nopass sanitize-payload ~* &* +@all]", _c.Call("ACL", "LIST"));
        Assert.Equal("[flags, [off, sanitize-payload], passwords, [], commands, -@all, keys, , channels, , selectors, []]", _c.Call("ACL", "GETUSER", "bob"));
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "bob", "on", ">p1", ">p2", "~k1", "%R~r*", "%W~w*", "&ch", "+get", "+set", "-set", "+@hash"));
        Assert.Equal($"[user bob on sanitize-payload #{Sha("p1")} #{Sha("p2")} ~k1 %R~r* %W~w* resetchannels &ch -@all +get -set +@hash, user default on nopass sanitize-payload ~* &* +@all]",
            _c.Call("ACL", "LIST"));
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "bob", "<p1", "resetkeys", "allkeys", "allchannels", "+@all", "-@dangerous"));
        Assert.Equal($"[flags, [on, sanitize-payload], passwords, [{Sha("p2")}], commands, +@all -@dangerous, keys, ~*, channels, &*, selectors, []]",
            _c.Call("ACL", "GETUSER", "bob"));
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "bob", "reset"));
        Assert.Equal("[flags, [off, sanitize-payload], passwords, [], commands, -@all, keys, , channels, , selectors, []]", _c.Call("ACL", "GETUSER", "bob"));
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "bob", "nopass", "skip-sanitize-payload", $"#{Sha("x")}"));
        Assert.Equal($"[flags, [off, skip-sanitize-payload], passwords, [{Sha("x")}], commands, -@all, keys, , channels, , selectors, []]", _c.Call("ACL", "GETUSER", "bob"));
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "bob", $"!{Sha("x")}", "+select|0", "+config|get"));
        Assert.Equal("[flags, [off, skip-sanitize-payload], passwords, [], commands, -@all +select|0 +config|get, keys, , channels, , selectors, []]", _c.Call("ACL", "GETUSER", "bob"));
    }

    [Fact]
    public void SetUserErrors()
    {
        Assert.Equal("-ERR Error in ACL SETUSER modifier '+nosuch': Unknown command or category name in ACL", _c.Call("ACL", "SETUSER", "x", "+nosuch"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '-@nosuch': Unknown command or category name in ACL", _c.Call("ACL", "SETUSER", "x", "-@nosuch"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier 'bogus': Syntax error", _c.Call("ACL", "SETUSER", "x", "bogus"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '#abc': The password hash must be exactly 64 characters and contain only lowercase hexadecimal characters", _c.Call("ACL", "SETUSER", "x", "#abc"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '<nope': The password you are trying to remove from the user does not exist", _c.Call("ACL", "SETUSER", "x", "<nope"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '~foo': Adding a pattern after the * pattern (or the 'allkeys' flag) is not valid and does not have any effect. Try 'resetkeys' to start with an empty list of patterns",
            _c.Call("ACL", "SETUSER", "x", "~*", "~foo"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '&foo': Adding a pattern after the * pattern (or the 'allchannels' flag) is not valid and does not have any effect. Try 'resetchannels' to start with an empty list of channels",
            _c.Call("ACL", "SETUSER", "x", "&*", "&foo"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '+config|get|x': Allowing first-arg of a subcommand is not supported", _c.Call("ACL", "SETUSER", "x", "+config|get|x"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '+config|nosuch': Unknown command or category name in ACL", _c.Call("ACL", "SETUSER", "x", "+config|nosuch"));
        Assert.Equal("-ERR Error in ACL SETUSER modifier '%X~a': Syntax error", _c.Call("ACL", "SETUSER", "x", "%X~a"));
        Assert.Equal("-ERR Usernames can't contain spaces or null characters", _c.Call("ACL", "SETUSER", "a b"));
        // failed SETUSER does not create the user
        Assert.Equal("[default]", _c.Call("ACL", "USERS"));
        Assert.Equal("-ERR The 'default' user cannot be removed", _c.Call("ACL", "DELUSER", "default"));
        Assert.Equal(":0", _c.Call("ACL", "DELUSER", "nobody"));
    }

    [Fact]
    public void AuthAndPermissions()
    {
        _c.Call("ACL", "SETUSER", "alice", "on", ">secret", "~cached:*", "+get", "+acl|whoami");
        using var a = _srv.Client();
        Assert.Equal("-WRONGPASS invalid username-password pair or user is disabled.", a.Call("AUTH", "alice", "wrong"));
        Assert.Equal("+OK", a.Call("AUTH", "alice", "secret"));
        Assert.Equal("alice", a.Call("ACL", "WHOAMI"));
        Assert.Equal("(nil)", a.Call("GET", "cached:1"));
        Assert.Equal("-NOPERM No permissions to access a key", a.Call("GET", "other"));
        Assert.Equal("-NOPERM User alice has no permissions to run the 'set' command", a.Call("SET", "cached:1", "v"));
        Assert.Equal("-NOPERM User alice has no permissions to run the 'acl|list' command", a.Call("ACL", "LIST"));
        // no_auth commands are always allowed
        Assert.Equal("+OK", a.Call("AUTH", "alice", "secret"));
        // MULTI: denied commands abort the transaction
        _c.Call("ACL", "SETUSER", "alice", "+multi", "+exec");
        Assert.Equal("+OK", a.Call("MULTI"));
        Assert.Equal("-NOPERM User alice has no permissions to run the 'incr' command", a.Call("INCR", "cached:1"));
        Assert.Equal("-EXECABORT Transaction discarded because of previous errors.", a.Call("EXEC"));

        // disabled user
        _c.Call("ACL", "SETUSER", "alice", "off");
        using var b = _srv.Client();
        Assert.Equal("-WRONGPASS invalid username-password pair or user is disabled.", b.Call("AUTH", "alice", "secret"));
        Assert.Equal("-WRONGPASS invalid username-password pair or user is disabled.", b.Call("HELLO", "3", "AUTH", "alice", "secret"));

        Assert.Contains("acl_access_denied_cmd:3", _c.Call("INFO", "stats"));
        Assert.Contains("acl_access_denied_key:1", _c.Call("INFO", "stats"));
        Assert.Contains("acl_access_denied_auth:3", _c.Call("INFO", "stats"));
    }

    [Fact]
    public void ChannelPermissions()
    {
        _c.Call("ACL", "SETUSER", "p", "on", "nopass", "+@all", "~*", "resetchannels", "&news.*");
        using var a = _srv.Client();
        a.Call("AUTH", "p", "x");
        Assert.Equal(":0", a.Call("PUBLISH", "news.1", "hi"));
        Assert.Equal("-NOPERM No permissions to access a channel", a.Call("PUBLISH", "sport", "hi"));
        Assert.Equal("-NOPERM No permissions to access a channel", a.Call("SUBSCRIBE", "news.1", "sport"));
        // pattern subscriptions must match a permitted pattern literally
        Assert.Equal("-NOPERM No permissions to access a channel", a.Call("PSUBSCRIBE", "news.1*"));
        Assert.Equal("[psubscribe, news.*, :1]", a.Call("PSUBSCRIBE", "news.*"));
        // removing the permission disconnects the subscribed client
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "p", "resetchannels"));
        Assert.ThrowsAny<Exception>(() => { a.Call("PING"); a.Call("PING"); });
    }

    [Fact]
    public void DryRunAndSelectors()
    {
        _c.Call("ACL", "SETUSER", "r", "on", "nopass", "%R~read:*", "%W~write:*", "+@all", "-@dangerous", "&chan");
        Assert.Equal("+OK", _c.Call("ACL", "DRYRUN", "r", "GET", "read:1"));
        Assert.Equal("User r has no permissions to access the 'read:1' key", _c.Call("ACL", "DRYRUN", "r", "SET", "read:1", "v"));
        Assert.Equal("+OK", _c.Call("ACL", "DRYRUN", "r", "SET", "write:1", "v"));
        Assert.Equal("User r has no permissions to run the 'flushall' command", _c.Call("ACL", "DRYRUN", "r", "FLUSHALL"));
        Assert.Equal("User r has no permissions to access the 'other' channel", _c.Call("ACL", "DRYRUN", "r", "PUBLISH", "other", "m"));
        Assert.Equal("-ERR User 'nobody' not found", _c.Call("ACL", "DRYRUN", "nobody", "GET", "x"));
        Assert.Equal("-ERR Command 'nosuch' not found", _c.Call("ACL", "DRYRUN", "r", "nosuch"));
        Assert.Equal("-ERR wrong number of arguments for 'get' command", _c.Call("ACL", "DRYRUN", "r", "GET"));

        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "s", "on", "nopass", "+get", "~a*", "(+set", "~b*)"));
        Assert.Equal("user s on nopass sanitize-payload ~a* resetchannels -@all +get (~b* resetchannels -@all +set)", _c.Call("ACL", "LIST").TrimEnd(']').Split(", ")[2]);
        Assert.Equal("[flags, [on, nopass, sanitize-payload], passwords, [], commands, -@all +get, keys, ~a*, channels, , selectors, [[commands, -@all +set, keys, ~b*, channels, ]]]",
            _c.Call("ACL", "GETUSER", "s"));
        Assert.Equal("+OK", _c.Call("ACL", "DRYRUN", "s", "SET", "b1", "v"));
        Assert.Equal("+OK", _c.Call("ACL", "DRYRUN", "s", "GET", "a1"));
        Assert.Equal("User s has no permissions to access the 'a1' key", _c.Call("ACL", "DRYRUN", "s", "SET", "a1", "v"));
        Assert.Equal("User s has no permissions to run the 'del' command", _c.Call("ACL", "DRYRUN", "s", "DEL", "a1"));
        Assert.Equal("-ERR Unmatched parenthesis in acl selector starting at '(+set ~c*'.", _c.Call("ACL", "SETUSER", "s", "(+set", "~c*"));
        Assert.Equal("+OK", _c.Call("ACL", "SETUSER", "s", "clearselectors"));
        Assert.Equal("User s has no permissions to run the 'set' command", _c.Call("ACL", "DRYRUN", "s", "SET", "b1", "v"));
    }

    [Fact]
    public void AclLog()
    {
        _c.Call("ACL", "SETUSER", "alice", "on", ">pw", "~k*", "+get");
        using var a = _srv.Client();
        a.Call("AUTH", "alice", "pw");
        a.Call("SET", "k", "v");
        a.Call("SET", "k", "v");
        a.Call("GET", "x");
        a.Call("AUTH", "ghost", "pw");
        var log = _c.Call("ACL", "LOG");
        var entries = log[2..^2].Split("], [");
        Assert.Equal(3, entries.Length);
        Assert.StartsWith("count, :1, reason, auth, context, toplevel, object, AUTH, username, ghost, age-seconds, ", entries[0]);
        Assert.StartsWith("count, :1, reason, key, context, toplevel, object, x, username, alice, age-seconds, ", entries[1]);
        Assert.StartsWith("count, :2, reason, command, context, toplevel, object, set, username, alice, age-seconds, ", entries[2]);
        Assert.Contains("client-info, id=", entries[2]);
        Assert.Contains(" user=alice ", entries[2]);
        Assert.Contains("entry-id, :0, timestamp-created, :", entries[2]);
        Assert.StartsWith("[[count, :1, reason, auth", _c.Call("ACL", "LOG", "1"));
        Assert.Equal("[]", _c.Call("ACL", "LOG", "0"));
        Assert.Equal("-ERR value is out of range, must be positive", _c.Call("ACL", "LOG", "-1"));
        Assert.Equal("-ERR value is not an integer or out of range", _c.Call("ACL", "LOG", "abc"));
        Assert.Equal("+OK", _c.Call("ACL", "LOG", "RESET"));
        Assert.Equal("[]", _c.Call("ACL", "LOG"));

        _c.Call("CONFIG", "SET", "acllog-max-len", "1");
        a.Call("SET", "k", "v");
        a.Call("GET", "y");
        Assert.StartsWith("[[count, :1, reason, key", _c.Call("ACL", "LOG"));
        Assert.Equal(1, _c.Call("ACL", "LOG").Split("reason").Length - 1);
    }

    [Fact]
    public void RequirePassUpdatesDefaultUser()
    {
        Assert.Equal("+OK", _c.Call("CONFIG", "SET", "requirepass", "foo"));
        Assert.Equal($"[user default on sanitize-payload #{Sha("foo")} ~* &* +@all]",
            _c.Call("ACL", "LIST"));
        using (var b = _srv.Client())
        {
            Assert.Equal("-NOAUTH Authentication required.", b.Call("GET", "x"));
            Assert.Equal("-WRONGPASS invalid username-password pair or user is disabled.", b.Call("AUTH", "bar"));
            Assert.Equal("+OK", b.Call("AUTH", "foo"));
            Assert.Equal("(nil)", b.Call("GET", "x"));
        }
        Assert.Equal("+OK", _c.Call("CONFIG", "SET", "requirepass", ""));
        using (var b = _srv.Client())
            Assert.Equal("(nil)", b.Call("GET", "x"));
        Assert.Equal("[user default on nopass sanitize-payload ~* &* +@all]", _c.Call("ACL", "LIST"));
    }

    [Fact]
    public void RequirePassAtStartupAndConfigUsers()
    {
        using var srv = new TestServer(cfg =>
        {
            cfg.Set("requirepass", "pw", startup: true);
            cfg.ExtraDirectives.Add(["user", "cfguser", "on", ">x", "~*", "+@all"]);
        });
        using var c = srv.Client();
        Assert.Equal("-NOAUTH Authentication required.", c.Call("PING"));
        Assert.Equal("+OK", c.Call("AUTH", "cfguser", "x"));
        Assert.Equal("cfguser", c.Call("ACL", "WHOAMI"));
        Assert.Equal("[cfguser, default]", c.Call("ACL", "USERS"));
        using var d = srv.Client();
        Assert.Equal("+OK", d.Call("AUTH", "pw"));
    }

    [Fact]
    public void DelUserKillsClients()
    {
        _c.Call("ACL", "SETUSER", "tmp", "on", "nopass", "+@all", "~*");
        using var a = _srv.Client();
        Assert.Equal("+OK", a.Call("AUTH", "tmp", "x"));
        Assert.Equal(":1", _c.Call("ACL", "DELUSER", "tmp", "nobody"));
        Assert.ThrowsAny<Exception>(() => { a.Call("PING"); a.Call("PING"); });
    }

    [Fact]
    public void CatAndGenPass()
    {
        var cats = _c.Call("ACL", "CAT");
        Assert.Equal("[keyspace, read, write, set, sortedset, list, hash, string, bitmap, hyperloglog, geo, stream, pubsub, admin, fast, slow, blocking, dangerous, connection, transaction, scripting, search, json, timeseries, bloom, cuckoo, topk, cms, tdigest]", cats);
        var dangerous = _c.Call("ACL", "CAT", "dangerous");
        Assert.Contains("flushall", dangerous);
        Assert.Contains("config|set", dangerous);
        Assert.DoesNotContain(" get,", _c.Call("ACL", "CAT", "keyspace"));
        Assert.Contains("get", _c.Call("ACL", "CAT", "read"));
        Assert.Equal("-ERR Unknown category 'nosuch'", _c.Call("ACL", "CAT", "nosuch"));
        Assert.Equal(64, _c.Call("ACL", "GENPASS").Length);
        Assert.Equal(8, _c.Call("ACL", "GENPASS", "32").Length);
        Assert.Equal(2, _c.Call("ACL", "GENPASS", "5").Length);
        Assert.Equal("-ERR ACL GENPASS argument must be the number of bits for the output password, a positive number up to 4096", _c.Call("ACL", "GENPASS", "0"));
        Assert.StartsWith("[+ACL <subcommand> [<arg> [value] [opt] ...]. Subcommands are:, +CAT [<category>]", _c.Call("ACL", "HELP"));
    }

    [Fact]
    public void AclFileLoadSave()
    {
        Assert.StartsWith("-ERR This Redis instance is not configured to use an ACL file.", _c.Call("ACL", "LOAD"));
        Assert.StartsWith("-ERR This Redis instance is not configured to use an ACL file.", _c.Call("ACL", "SAVE"));

        var path = Path.Combine(Path.GetTempPath(), "fakeredis-acl-" + Guid.NewGuid().ToString("N") + ".acl");
        File.WriteAllText(path, "user fileuser on nopass ~* +ping\n");
        try
        {
            using var srv = new TestServer(cfg => cfg.Set("aclfile", path, startup: true));
            using var c = srv.Client();
            Assert.Equal("[default, fileuser]", c.Call("ACL", "USERS"));
            Assert.Equal("+OK", c.Call("ACL", "SETUSER", "other", "on", ">p"));
            Assert.Equal("+OK", c.Call("ACL", "SAVE"));
            var text = File.ReadAllText(path);
            Assert.Contains("user other on sanitize-payload #", text);
            Assert.Contains("user fileuser on nopass sanitize-payload ~* resetchannels -@all +ping", text);
            File.WriteAllText(path, "user only on nopass +@all ~*\n");
            using var u = srv.Client();
            u.Call("AUTH", "other", "p");
            Assert.Equal("+OK", c.Call("ACL", "LOAD"));
            Assert.Equal("[default, only]", c.Call("ACL", "USERS"));
            Assert.ThrowsAny<Exception>(() => { u.Call("PING"); u.Call("PING"); });
            File.WriteAllText(path, "user bad on +nosuch\n");
            Assert.StartsWith("-ERR " + path + ":1: Error in user declaration 'bad': Unknown command or category name in ACL", c.Call("ACL", "LOAD"));
            Assert.Equal("[default, only]", c.Call("ACL", "USERS"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void DefaultUserDisabledRequiresAuth()
    {
        _c.Call("ACL", "SETUSER", "admin", "on", ">a", "+@all", "~*", "&*");
        _c.Call("ACL", "SETUSER", "default", "off");
        using var b = _srv.Client();
        Assert.Equal("-NOAUTH Authentication required.", b.Call("GET", "x"));
        Assert.Equal("+OK", b.Call("AUTH", "admin", "a"));
        Assert.Equal("(nil)", b.Call("GET", "x"));
        Assert.Equal("+RESET", b.Call("RESET"));
        Assert.Equal("-NOAUTH Authentication required.", b.Call("GET", "x"));
    }
}
