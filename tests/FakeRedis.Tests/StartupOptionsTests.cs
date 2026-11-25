using FakeRedis.Server;

namespace FakeRedis.Tests;

/// <summary>Command line handling must match redis-server main() (src/server.c).</summary>
public sealed class StartupOptionsTests
{
    private static ServerConfig Apply(params string[] args)
    {
        var cfg = new ServerConfig();
        StartupOptions.Apply(cfg, args);
        return cfg;
    }

    [Fact]
    public void OptionsBecomeQuotedConfigLines()
    {
        // --save "60 1" and --save 60 1 300 10 are both accepted; "--port 6380" may be one argument.
        Assert.Equal("60 1", Apply("--save", "60 1").Get("save"));
        Assert.Equal("60 1 300 10", Apply("--save", "60", "1", "300", "10").Get("save"));
        Assert.Equal("6380", Apply("--port 6380").Get("port"));
        // A value right after an option name is taken even if it starts with "--".
        Assert.Equal("--secret", Apply("--requirepass", "--secret").Get("requirepass"));
        Assert.Equal("a \"b\" c", Apply("--requirepass", "a \"b\" c").Get("requirepass"));
    }

    [Fact]
    public void SaveWithoutValueMeansEmpty()
    {
        var cfg = Apply("--save", "60 1", "--save", "--port", "6380");
        Assert.Equal("", cfg.Get("save"));
        Assert.Equal("6380", cfg.Get("port"));
        Assert.Equal("", Apply("--save", "60 1", "--save").Get("save"));
    }

    [Fact]
    public void ConfigFileThenOptions()
    {
        var path = Path.Combine(Path.GetTempPath(), "fakeredis-conf-" + Guid.NewGuid().ToString("N") + ".conf");
        File.WriteAllText(path, "port 7000\nmaxmemory 1mb\n");
        try
        {
            var cfg = Apply(path, "--port", "7001");
            Assert.Equal("7001", cfg.Get("port"));
            Assert.Equal("1048576", cfg.Get("maxmemory"));
            Assert.Equal(Path.GetFullPath(path), cfg.ConfigFile);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LogfileIsRelativeToDirAndMustBeOpenable()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fakeredis-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Apply("--dir", dir, "--logfile", "redis.log");
            Assert.True(File.Exists(Path.Combine(dir, "redis.log")));
            var ex = Assert.Throws<InvalidOperationException>(() => Apply("--dir", dir, "--logfile", "missing/redis.log"));
            Assert.Equal($"\n*** FATAL CONFIG FILE ERROR (Redis {RedisServer.RedisVersion}) ***\nCan't open the log file: No such file or directory", ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SyslogOptionsAreAccepted()
    {
        var cfg = Apply("--syslog-enabled", "yes", "--syslog-ident", "myapp", "--syslog-facility", "LOCAL3");
        Assert.Equal("local3", cfg.Get("syslog-facility"));
        var ex = Assert.Throws<InvalidOperationException>(() => Apply("--syslog-facility", "kern"));
        Assert.EndsWith("\nargument(s) must be one of the following: user, local0, local1, local2, local3, local4, local5, local6, local7", ex.Message);
    }

    [Fact]
    public void ErrorsUseRedisFatalConfigFormat()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Apply("--port", "abc"));
        Assert.Equal($"\n*** FATAL CONFIG FILE ERROR (Redis {RedisServer.RedisVersion}) ***\nReading the configuration file, at line 2\n>>> 'port \"abc\"'\nargument couldn't be parsed into an integer", ex.Message);
        ex = Assert.Throws<InvalidOperationException>(() => Apply("--no-such-option", "1"));
        Assert.EndsWith("\nBad directive or wrong number of arguments", ex.Message);
    }
}
