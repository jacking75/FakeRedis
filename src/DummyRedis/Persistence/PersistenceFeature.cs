using System.Globalization;
using DummyRedis.Commands;
using DummyRedis.Server;

namespace DummyRedis.Persistence;

/// <summary>
/// Wires persistence into the server: startup loading (AOF or RDB), AOF feeding, save points, shutdown save,
/// CONFIG SET appendonly, INFO persistence. Runs last (high Order) so module types and function hooks registered
/// by other features are available while loading.
/// </summary>
public sealed class PersistenceFeature : IServerFeature
{
    public int Order => 1_000_000;

    public void Initialize(RedisServer server)
    {
        var st = PersistenceState.Of(server);
        var aof = st.Aof = new AofManager(server);

        ServerCommands.ReplaceInfoSection("persistence", PersistenceInfo);

        server.Propagated += (db, args) => aof.Feed(db, args);
        server.Cron += () => OnCron(server);
        server.ShuttingDown += mode => OnShutdown(server, mode);
        server.ShutdownToken.Token.Register(() => { lock (server.Lock) aof.Stop(); });
        server.CommandExecuted += (client, cmd, args, reply, _) =>
        {
            // FLUSHALL saves the (now empty) dataset when save points are configured, like Redis.
            if (cmd.Name == "flushall" && reply is not Protocol.ErrorReply && server.Config.SavePoints.Count > 0 && !server.Loading)
            {
                if (RdbPersistence.Save(server)) server.Dirty++;
            }
        };
        server.Config.Changed += (name, value) =>
        {
            if (name != "appendonly") return;
            lock (server.Lock)
            {
                if (value == "yes" && !aof.Active)
                {
                    // like startAppendOnly(): rewrite the AOF from the current dataset, then append to a new incr file
                    aof.Rewrite(enableAppend: true);
                }
                else if (value == "no" && aof.Active)
                {
                    aof.Stop();
                }
            }
        };

        LoadDataAtStartup(server, st, aof);
    }

    private static void LoadDataAtStartup(RedisServer server, PersistenceState st, AofManager aof)
    {
        lock (server.Lock)
        {
            var started = DateTimeOffset.UtcNow;
            bool aofOn = server.Config.GetBool("appendonly");
            try
            {
                if (aofOn)
                {
                    bool existed = aof.Load();
                    if (existed) server.Log("notice", $"DB loaded from append only file: {(DateTimeOffset.UtcNow - started).TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)} seconds");
                    aof.OpenOnStartup(existed);
                }
                else
                {
                    var path = RdbPersistence.RdbPath(server);
                    if (File.Exists(path))
                    {
                        RdbPersistence.LoadFile(server, path);
                        server.Log("notice", $"Done loading RDB, keys loaded: {st.LastLoadKeysLoaded}, keys expired: {st.LastLoadKeysExpired}.");
                        server.Log("notice", $"DB loaded from disk: {(DateTimeOffset.UtcNow - started).TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture)} seconds");
                    }
                }
            }
            catch (RdbException ex)
            {
                server.Log("warning", ex.Message);
                throw new InvalidOperationException("Fatal error loading the DB: " + ex.Message, ex);
            }
            finally
            {
                server.Loading = false;
            }
            server.Dirty = 0;
            server.LastSaveUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
    }

    private static void OnCron(RedisServer server)
    {
        var st = PersistenceState.Of(server);
        st.Aof?.Cron();
        CheckSavePoints(server, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    /// <summary>Triggers a save when a "save &lt;seconds&gt; &lt;changes&gt;" point is reached. Returns true if a save happened.</summary>
    public static bool CheckSavePoints(RedisServer server, long nowUnix)
    {
        var st = PersistenceState.Of(server);
        foreach (var (seconds, changes) in server.Config.SavePoints)
        {
            // CONFIG_BGSAVE_RETRY_DELAY = 5 seconds after a failed save
            if (server.Dirty >= changes && nowUnix - server.LastSaveUnix > seconds &&
                (nowUnix - st.LastBgsaveTryUnix > 5 || st.LastBgsaveStatus == "ok"))
            {
                server.Log("notice", $"{changes} changes in {seconds} seconds. Saving...");
                return RdbPersistence.Save(server);
            }
        }
        return false;
    }

    private static void OnShutdown(RedisServer server, string? mode)
    {
        var st = PersistenceState.Of(server);
        if (st.Aof is { Active: true })
        {
            server.Log("notice", "Calling fsync() on the AOF file.");
            st.Aof.Stop();
        }
        if (mode != "nosave" && (mode == "save" || server.Config.SavePoints.Count > 0))
        {
            server.Log("notice", "Saving the final RDB snapshot before exiting.");
            RdbPersistence.Save(server);
        }
    }

    private static IEnumerable<(string, string)> PersistenceInfo(RedisServer s)
    {
        var st = PersistenceState.Of(s);
        var aof = st.Aof;
        bool aofOn = aof?.Active ?? false;
        yield return ("loading", s.Loading ? "1" : "0");
        yield return ("async_loading", "0");
        yield return ("current_cow_peak", "0");
        yield return ("current_cow_size", "0");
        yield return ("current_cow_size_age", "0");
        yield return ("current_fork_perc", "0.00");
        yield return ("current_save_keys_processed", "0");
        yield return ("current_save_keys_total", "0");
        yield return ("rdb_changes_since_last_save", s.Dirty.ToString(CultureInfo.InvariantCulture));
        yield return ("rdb_bgsave_in_progress", "0");
        yield return ("rdb_last_save_time", s.LastSaveUnix.ToString(CultureInfo.InvariantCulture));
        yield return ("rdb_last_bgsave_status", st.LastBgsaveStatus);
        yield return ("rdb_last_bgsave_time_sec", st.LastBgsaveTimeSec.ToString(CultureInfo.InvariantCulture));
        yield return ("rdb_current_bgsave_time_sec", "-1");
        yield return ("rdb_saves", st.RdbSaves.ToString(CultureInfo.InvariantCulture));
        yield return ("rdb_last_cow_size", "0");
        yield return ("rdb_last_load_keys_expired", st.LastLoadKeysExpired.ToString(CultureInfo.InvariantCulture));
        yield return ("rdb_last_load_keys_loaded", st.LastLoadKeysLoaded.ToString(CultureInfo.InvariantCulture));
        yield return ("aof_enabled", aofOn ? "1" : "0");
        yield return ("aof_rewrite_in_progress", "0");
        yield return ("aof_rewrite_scheduled", "0");
        yield return ("aof_last_rewrite_time_sec", (aof?.LastRewriteTimeSec ?? -1).ToString(CultureInfo.InvariantCulture));
        yield return ("aof_current_rewrite_time_sec", "-1");
        yield return ("aof_last_bgrewrite_status", aof?.LastBgrewriteStatus ?? "ok");
        yield return ("aof_rewrites", (aof?.Rewrites ?? 0).ToString(CultureInfo.InvariantCulture));
        yield return ("aof_rewrites_consecutive_failures", (aof?.RewriteConsecutiveFailures ?? 0).ToString(CultureInfo.InvariantCulture));
        yield return ("aof_last_write_status", aof?.LastWriteStatus ?? "ok");
        yield return ("aof_last_cow_size", "0");
        yield return ("module_fork_in_progress", "0");
        yield return ("module_fork_last_cow_size", "0");
        if (aofOn)
        {
            yield return ("aof_current_size", aof!.CurrentSize().ToString(CultureInfo.InvariantCulture));
            yield return ("aof_base_size", aof.RewriteBaseSize.ToString(CultureInfo.InvariantCulture));
            yield return ("aof_pending_rewrite", "0");
            yield return ("aof_buffer_length", "0");
            yield return ("aof_pending_bio_fsync", "0");
            yield return ("aof_delayed_fsync", "0");
        }
    }
}
