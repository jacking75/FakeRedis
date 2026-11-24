using System.Globalization;
using System.Numerics;
using DummyRedis.Protocol;
using DummyRedis.Server;
using DummyRedis.Storage;

namespace DummyRedis.Commands;

/// <summary>
/// Geo commands (geo.c / geohash.c / geohash_helper.c). Points live in a sorted set whose score is the 52-bit
/// interleaved geohash, exactly like Redis. Searches are brute force over every member.
/// </summary>
public static class GeoCommands
{
    public const double LatMin = -85.05112878, LatMax = 85.05112878, LongMin = -180, LongMax = 180;
    public const int StepMax = 26;
    public const double EarthRadiusInMeters = 6372797.560856;
    private const double DegToRad = Math.PI / 180.0;
    private const string Alphabet = "0123456789bcdefghjkmnpqrstuvwxyz";

    // ---------------- geohash ----------------

    private static ulong Interleave64(uint xlo, uint ylo)
    {
        ulong r = 0;
        for (int i = 0; i < 32; i++)
        {
            r |= (ulong)((xlo >> i) & 1) << (2 * i);
            r |= (ulong)((ylo >> i) & 1) << (2 * i + 1);
        }
        return r;
    }

    /// <summary>Returns lat part in the low 32 bits and long part in the high 32 bits (like deinterleave64).</summary>
    private static ulong Deinterleave64(ulong bits)
    {
        uint x = 0, y = 0;
        for (int i = 0; i < 32; i++)
        {
            x |= (uint)((bits >> (2 * i)) & 1) << i;
            y |= (uint)((bits >> (2 * i + 1)) & 1) << i;
        }
        return x | ((ulong)y << 32);
    }

    public static bool Encode(double latMin, double latMax, double longMin, double longMax, double longitude, double latitude, int step, out ulong bits)
    {
        bits = 0;
        if (longitude > 180 || longitude < -180 || latitude > 85.05112878 || latitude < -85.05112878) return false;
        if (latitude < latMin || latitude > latMax || longitude < longMin || longitude > longMax) return false;
        double latOffset = (latitude - latMin) / (latMax - latMin);
        double longOffset = (longitude - longMin) / (longMax - longMin);
        latOffset *= 1UL << step;
        longOffset *= 1UL << step;
        bits = Interleave64((uint)latOffset, (uint)longOffset);
        return true;
    }

    /// <summary>geohashEncodeWGS84 + geohashAlign52Bits.</summary>
    public static ulong EncodeScore(double longitude, double latitude)
    {
        Encode(LatMin, LatMax, LongMin, LongMax, longitude, latitude, StepMax, out var bits);
        return bits;
    }

    /// <summary>geohashDecodeToLongLatWGS84: center of the cell, clamped.</summary>
    public static (double lon, double lat) DecodeScore(double score)
    {
        ulong bits = (ulong)score;
        ulong sep = Deinterleave64(bits);
        double latScale = LatMax - LatMin, longScale = LongMax - LongMin;
        uint ilato = (uint)sep, ilono = (uint)(sep >> 32);
        double div = 1UL << StepMax;
        double latMin = LatMin + (ilato * 1.0 / div) * latScale;
        double latMax = LatMin + ((ilato + 1) * 1.0 / div) * latScale;
        double lonMin = LongMin + (ilono * 1.0 / div) * longScale;
        double lonMax = LongMin + ((ilono + 1) * 1.0 / div) * longScale;
        double x = (lonMin + lonMax) / 2;
        if (x > LongMax) x = LongMax;
        if (x < LongMin) x = LongMin;
        double y = (latMin + latMax) / 2;
        if (y > LatMax) y = LatMax;
        if (y < LatMin) y = LatMin;
        return (x, y);
    }

    public static double LatDistance(double lat1d, double lat2d) => EarthRadiusInMeters * Math.Abs(lat2d * DegToRad - lat1d * DegToRad);

    public static double Distance(double lon1d, double lat1d, double lon2d, double lat2d)
    {
        double lon1r = lon1d * DegToRad, lon2r = lon2d * DegToRad;
        double v = Math.Sin((lon2r - lon1r) / 2);
        if (v == 0.0) return LatDistance(lat1d, lat2d);
        double lat1r = lat1d * DegToRad, lat2r = lat2d * DegToRad;
        double u = Math.Sin((lat2r - lat1r) / 2);
        double a = u * u + Math.Cos(lat1r) * Math.Cos(lat2r) * v * v;
        return 2.0 * EarthRadiusInMeters * Math.Asin(Math.Sqrt(a));
    }

    // ---------------- formatting ----------------

    /// <summary>fixedpoint_d2string(d, 4): llrint(d*10^4) printed with 4 decimals.</summary>
    public static string FormatDistance(double d)
    {
        double scaled = Math.Round(d * 10000.0, MidpointRounding.ToEven);
        if (double.IsNaN(scaled) || double.IsInfinity(scaled)) return RStr.FormatDouble(d);
        long sv = (long)scaled;
        bool neg = sv < 0;
        ulong v = neg ? (ulong)(-sv) : (ulong)sv;
        var s = (v / 10000).ToString(CultureInfo.InvariantCulture) + "." + (v % 10000).ToString("D4", CultureInfo.InvariantCulture);
        return neg ? "-" + s : s;
    }

    /// <summary>ld2string(LD_STR_HUMAN): "%.17Lf" of the exact double value with trailing zeros removed.</summary>
    public static string FormatHumanLongDouble(double d)
    {
        if (double.IsInfinity(d)) return d > 0 ? "inf" : "-inf";
        if (double.IsNaN(d)) return "nan";
        bool neg = d < 0 || (d == 0 && double.IsNegative(d));
        long bitsRaw = BitConverter.DoubleToInt64Bits(Math.Abs(d));
        int exp = (int)((bitsRaw >> 52) & 0x7FF);
        long mant = bitsRaw & 0xFFFFFFFFFFFFFL;
        if (exp == 0) exp = 1; else mant |= 1L << 52;
        exp -= 1075; // value = mant * 2^exp
        BigInteger scaled = new BigInteger(mant) * BigInteger.Pow(10, 17);
        BigInteger q;
        if (exp >= 0) q = scaled << exp;
        else
        {
            int sh = -exp;
            q = scaled >> sh;
            BigInteger rem = scaled - (q << sh);
            BigInteger half = BigInteger.One << (sh - 1);
            int cmp = rem.CompareTo(half);
            if (cmp > 0 || (cmp == 0 && !q.IsEven)) q += 1;
        }
        var digits = q.ToString(CultureInfo.InvariantCulture).PadLeft(18, '0');
        var intPart = digits[..^17];
        var frac = digits[^17..].TrimEnd('0');
        var s = frac.Length > 0 ? intPart + "." + frac : intPart;
        if (neg && s != "0") s = "-" + s;
        return s;
    }

    private static Reply HumanDouble(double d) => new DoubleReply(d, FormatHumanLongDouble(d));

    // ---------------- argument helpers ----------------

    private static (double lon, double lat) ExtractLongLat(CommandContext ctx, int i)
    {
        double lon = ctx.ArgDouble(i), lat = ctx.ArgDouble(i + 1);
        if (lon < LongMin || lon > LongMax || lat < LatMin || lat > LatMax)
            throw new RedisException(string.Format(CultureInfo.InvariantCulture, "ERR invalid longitude,latitude pair {0:F6},{1:F6}", lon, lat));
        return (lon, lat);
    }

    private static double ExtractUnit(string u) => u.ToLowerInvariant() switch
    {
        "m" => 1,
        "km" => 1000,
        "ft" => 0.3048,
        "mi" => 1609.34,
        _ => throw new RedisException("ERR unsupported unit provided. please use M, KM, FT, MI"),
    };

    private static void ExtractDistance(CommandContext ctx, int i, out double conversion, out double radius)
    {
        radius = ctx.ArgDouble(i, "ERR need numeric radius");
        if (radius < 0) throw new RedisException("ERR radius cannot be negative");
        conversion = ExtractUnit(ctx.Arg(i + 1));
    }

    private static void ExtractBox(CommandContext ctx, int i, out double conversion, out double width, out double height)
    {
        width = ctx.ArgDouble(i, "ERR need numeric width");
        height = ctx.ArgDouble(i + 1, "ERR need numeric height");
        if (height < 0 || width < 0) throw new RedisException("ERR height or width cannot be negative");
        conversion = ExtractUnit(ctx.Arg(i + 2));
    }

    // ---------------- commands ----------------

    [RedisCommand("geoadd", -5, "write denyoom", 1, 1, 1, Group = "geo", Since = "3.2.0", Complexity = "O(log(N)) for each item added, where N is the number of elements in the sorted set.",
        Summary = "Adds one or more members to a geospatial index. The key is created if it doesn't exist.")]
    public static Reply GeoAdd(CommandContext ctx)
    {
        bool xx = false, nx = false, ch = false;
        int longidx = 2;
        while (longidx < ctx.Argc)
        {
            var opt = ctx.ArgUpper(longidx);
            if (opt == "NX") nx = true;
            else if (opt == "XX") xx = true;
            else if (opt == "CH") ch = true;
            else break;
            longidx++;
        }
        if ((ctx.Argc - longidx) % 3 != 0 || (xx && nx)) throw new RedisException(Errors.Syntax);
        int elements = (ctx.Argc - longidx) / 3;
        if (elements == 0) throw new RedisException(Errors.WrongArgs("zadd"));
        var items = new List<(ulong score, string member)>();
        for (int i = 0; i < elements; i++)
        {
            var (lon, lat) = ExtractLongLat(ctx, longidx + i * 3);
            items.Add((EncodeScore(lon, lat), ctx.Arg(longidx + i * 3 + 2)));
        }

        var key = ctx.Arg(1);
        var z = ctx.Db.Get<RZSet>(key);
        var prop = new List<string> { "ZADD", key };
        for (int i = 2; i < longidx; i++) prop.Add(ctx.Arg(i));
        foreach (var (score, member) in items) { prop.Add(score.ToString(CultureInfo.InvariantCulture)); prop.Add(member); }
        if (z == null)
        {
            if (xx) return R.Zero;
            z = new RZSet();
            ctx.Db.Set(key, z);
        }
        long added = 0, updated = 0;
        foreach (var (score, member) in items)
        {
            var old = z.GetScore(member);
            if (old == null)
            {
                if (xx) continue;
                z.Add(member, score);
                added++;
            }
            else
            {
                if (nx) continue;
                if (old.Value != score) { z.Add(member, score); updated++; }
            }
        }
        if (added + updated > 0)
        {
            ctx.Db.Touch(key);
            ctx.Notify(NotifyFlags.ZSet, "zadd", key);
            ctx.PropagateAsList(prop);
        }
        ctx.Db.RemoveIfEmpty(key);
        return R.Int(ch ? added + updated : added);
    }

    [RedisCommand("geopos", -2, "readonly", 1, 1, 1, Group = "geo", Since = "3.2.0", Complexity = "O(1) for each member requested.",
        Summary = "Returns the longitude and latitude of members from a geospatial index.")]
    public static Reply GeoPos(CommandContext ctx)
    {
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            var s = z?.GetScore(ctx.Arg(i));
            if (s == null) { res.Add(R.NilArray); continue; }
            var (lon, lat) = DecodeScore(s.Value);
            res.Add(R.Arr(HumanDouble(lon), HumanDouble(lat)));
        }
        return R.Arr(res);
    }

    [RedisCommand("geodist", -4, "readonly", 1, 1, 1, Group = "geo", Since = "3.2.0",
        Summary = "Returns the distance between two members of a geospatial index.")]
    public static Reply GeoDist(CommandContext ctx)
    {
        double toMeter = 1;
        if (ctx.Argc == 5) toMeter = ExtractUnit(ctx.Arg(4));
        else if (ctx.Argc > 5) throw new RedisException(Errors.Syntax);
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        if (z == null) return R.Nil;
        var s1 = z.GetScore(ctx.Arg(2));
        var s2 = z.GetScore(ctx.Arg(3));
        if (s1 == null || s2 == null) return R.Nil;
        var a = DecodeScore(s1.Value);
        var b = DecodeScore(s2.Value);
        return R.Bulk(FormatDistance(Distance(a.lon, a.lat, b.lon, b.lat) / toMeter));
    }

    [RedisCommand("geohash", -2, "readonly", 1, 1, 1, Group = "geo", Since = "3.2.0", Complexity = "O(1) for each member requested.",
        Summary = "Returns members from a geospatial index as geohash strings.")]
    public static Reply GeoHash(CommandContext ctx)
    {
        var z = ctx.Db.Get<RZSet>(ctx.Arg(1));
        var res = new List<Reply>();
        for (int i = 2; i < ctx.Argc; i++)
        {
            var s = z?.GetScore(ctx.Arg(i));
            if (s == null) { res.Add(R.Nil); continue; }
            var (lon, lat) = DecodeScore(s.Value);
            Encode(-90, 90, -180, 180, lon, lat, StepMax, out var bits);
            var buf = new char[11];
            for (int j = 0; j < 11; j++)
            {
                int idx = j == 10 ? 0 : (int)((bits >> (52 - ((j + 1) * 5))) & 0x1f);
                buf[j] = Alphabet[idx];
            }
            res.Add(R.Bulk(new string(buf)));
        }
        return R.Arr(res);
    }

    // ---------------- searches ----------------

    [Flags]
    private enum SearchFlags { RadiusCoords = 1, RadiusMember = 2, NoStore = 4, GeoSearch = 8, GeoSearchStore = 16 }

    private sealed record GeoPoint(string Member, double Score, double Lon, double Lat, double Dist);

    [RedisCommand("georadius", -6, "write denyoom", 1, 1, 1, Group = "geo", Since = "3.2.0", KeysMethod = nameof(GeoRadiusKeys), Complexity = "O(N+log(M)) where N is the number of elements inside the bounding box of the circular area delimited by center and radius and M is the number of items inside the index.",
        Summary = "Queries a geospatial index for members within a distance from a coordinate, optionally stores the result.")]
    public static Reply GeoRadius(CommandContext ctx) => Search(ctx, 1, SearchFlags.RadiusCoords);

    [RedisCommand("georadius_ro", -6, "readonly", 1, 1, 1, Group = "geo", Since = "3.2.10", Complexity = "O(N+log(M)) where N is the number of elements inside the bounding box of the circular area delimited by center and radius and M is the number of items inside the index.",
        Summary = "Returns members from a geospatial index that are within a distance from a coordinate.")]
    public static Reply GeoRadiusRo(CommandContext ctx) => Search(ctx, 1, SearchFlags.RadiusCoords | SearchFlags.NoStore);

    [RedisCommand("georadiusbymember", -5, "write denyoom", 1, 1, 1, Group = "geo", Since = "3.2.0", KeysMethod = nameof(GeoRadiusKeys), Complexity = "O(N+log(M)) where N is the number of elements inside the bounding box of the circular area delimited by center and radius and M is the number of items inside the index.",
        Summary = "Queries a geospatial index for members within a distance from a member, optionally stores the result.")]
    public static Reply GeoRadiusByMember(CommandContext ctx) => Search(ctx, 1, SearchFlags.RadiusMember);

    [RedisCommand("georadiusbymember_ro", -5, "readonly", 1, 1, 1, Group = "geo", Since = "3.2.10", Complexity = "O(N+log(M)) where N is the number of elements inside the bounding box of the circular area delimited by center and radius and M is the number of items inside the index.",
        Summary = "Returns members from a geospatial index that are within a distance from a member.")]
    public static Reply GeoRadiusByMemberRo(CommandContext ctx) => Search(ctx, 1, SearchFlags.RadiusMember | SearchFlags.NoStore);

    [RedisCommand("geosearch", -7, "readonly", 1, 1, 1, Group = "geo", Since = "6.2.0", Complexity = "O(N+log(M)) where N is the number of elements in the grid-aligned bounding box area around the shape provided as the filter and M is the number of items inside the shape",
        Summary = "Queries a geospatial index for members inside an area of a box or a circle.")]
    public static Reply GeoSearch(CommandContext ctx) => Search(ctx, 1, SearchFlags.GeoSearch);

    [RedisCommand("geosearchstore", -8, "write denyoom", 1, 2, 1, Group = "geo", Since = "6.2.0", Complexity = "O(N+log(M)) where N is the number of elements in the grid-aligned bounding box area around the shape provided as the filter and M is the number of items inside the shape",
        Summary = "Queries a geospatial index for members inside an area of a box or a circle, optionally stores the result.")]
    public static Reply GeoSearchStore(CommandContext ctx) => Search(ctx, 2, SearchFlags.GeoSearch | SearchFlags.GeoSearchStore);

    private static IEnumerable<int> GeoRadiusKeys(IReadOnlyList<string> args)
    {
        yield return 1;
        bool byMember = args[0].Contains("member", StringComparison.OrdinalIgnoreCase);
        for (int i = byMember ? 5 : 6; i < args.Count - 1; i++)
        {
            if (args[i].Equals("STORE", StringComparison.OrdinalIgnoreCase) || args[i].Equals("STOREDIST", StringComparison.OrdinalIgnoreCase))
            {
                yield return i + 1;
                i++;
            }
        }
    }

    private static Reply Search(CommandContext ctx, int srcKeyIndex, SearchFlags flags)
    {
        string? storeKey = null;
        bool storeDist = false;
        var zobj = ctx.Db.Get<RZSet>(ctx.Arg(srcKeyIndex));

        int baseArgs;
        double cx = 0, cy = 0, conversion = 1, radius = 0, width = 0, height = 0;
        bool circular = true;
        if (flags.HasFlag(SearchFlags.RadiusCoords))
        {
            baseArgs = 6;
            (cx, cy) = ExtractLongLat(ctx, 2);
            ExtractDistance(ctx, baseArgs - 2, out conversion, out radius);
        }
        else if (flags.HasFlag(SearchFlags.RadiusMember) && zobj == null)
        {
            baseArgs = 5;
        }
        else if (flags.HasFlag(SearchFlags.RadiusMember))
        {
            baseArgs = 5;
            var s = zobj!.GetScore(ctx.Arg(2)) ?? throw new RedisException("ERR could not decode requested zset member");
            (cx, cy) = DecodeScore(s);
            ExtractDistance(ctx, baseArgs - 2, out conversion, out radius);
        }
        else
        {
            baseArgs = 2;
            if (flags.HasFlag(SearchFlags.GeoSearchStore))
            {
                baseArgs = 3;
                storeKey = ctx.Arg(1);
            }
        }

        bool withDist = false, withHash = false, withCoords = false;
        bool fromMember = false, fromLoc = false, byRadius = false, byBox = false;
        int sort = 0; // 0 none, 1 asc, 2 desc
        bool any = false;
        long count = 0;
        bool geosearch = flags.HasFlag(SearchFlags.GeoSearch);
        bool noStore = flags.HasFlag(SearchFlags.NoStore);
        int remaining = ctx.Argc - baseArgs;
        for (int i = 0; i < remaining; i++)
        {
            int ai = baseArgs + i;
            var arg = ctx.ArgUpper(ai);
            if (arg == "WITHDIST") withDist = true;
            else if (arg == "WITHHASH") withHash = true;
            else if (arg == "WITHCOORD") withCoords = true;
            else if (arg == "ANY") any = true;
            else if (arg == "ASC") sort = 1;
            else if (arg == "DESC") sort = 2;
            else if (arg == "COUNT" && i + 1 < remaining)
            {
                count = ctx.ArgLong(ai + 1);
                if (count <= 0) throw new RedisException("ERR COUNT must be > 0");
                i++;
            }
            else if (arg == "STORE" && i + 1 < remaining && !noStore && !geosearch)
            {
                storeKey = ctx.Arg(ai + 1);
                storeDist = false;
                i++;
            }
            else if (arg == "STOREDIST" && i + 1 < remaining && !noStore && !geosearch)
            {
                storeKey = ctx.Arg(ai + 1);
                storeDist = true;
                i++;
            }
            else if (arg == "STOREDIST" && geosearch && flags.HasFlag(SearchFlags.GeoSearchStore))
            {
                storeDist = true;
            }
            else if (arg == "FROMMEMBER" && i + 1 < remaining && geosearch && !fromLoc)
            {
                if (zobj != null)
                {
                    var s = zobj.GetScore(ctx.Arg(ai + 1)) ?? throw new RedisException("ERR could not decode requested zset member");
                    (cx, cy) = DecodeScore(s);
                }
                fromMember = true;
                i++;
            }
            else if (arg == "FROMLONLAT" && i + 2 < remaining && geosearch && !fromMember)
            {
                (cx, cy) = ExtractLongLat(ctx, ai + 1);
                fromLoc = true;
                i += 2;
            }
            else if (arg == "BYRADIUS" && i + 2 < remaining && geosearch && !byBox)
            {
                ExtractDistance(ctx, ai + 1, out conversion, out radius);
                circular = true;
                byRadius = true;
                i += 2;
            }
            else if (arg == "BYBOX" && i + 3 < remaining && geosearch && !byRadius)
            {
                ExtractBox(ctx, ai + 1, out conversion, out width, out height);
                circular = false;
                byBox = true;
                i += 3;
            }
            else throw new RedisException(Errors.Syntax);
        }

        if (storeKey != null && (withDist || withHash || withCoords))
            throw new RedisException($"ERR {(flags.HasFlag(SearchFlags.GeoSearchStore) ? "GEOSEARCHSTORE" : "STORE option in GEORADIUS")} is not compatible with WITHDIST, WITHHASH and WITHCOORD options");
        if (geosearch && !(fromMember || fromLoc))
            throw new RedisException($"ERR exactly one of FROMMEMBER or FROMLONLAT can be specified for {ctx.Arg(0)}");
        if (geosearch && !(byRadius || byBox))
            throw new RedisException($"ERR exactly one of BYRADIUS and BYBOX can be specified for {ctx.Arg(0)}");
        if (any && count == 0)
            throw new RedisException("ERR the ANY argument requires COUNT argument");

        if (zobj == null)
        {
            if (storeKey != null)
            {
                if (ctx.Db.Delete(storeKey)) ctx.Notify(NotifyFlags.Generic, "del", storeKey);
                return R.Zero;
            }
            return R.EmptyArray;
        }

        if (count != 0 && sort == 0 && !any) sort = 1;

        // Brute force: test every member against the shape.
        var found = new List<GeoPoint>();
        foreach (var e in zobj.Sorted)
        {
            var (lon, lat) = DecodeScore(e.Score);
            double dist;
            if (circular)
            {
                dist = Distance(cx, cy, lon, lat);
                if (dist > radius * conversion) continue;
            }
            else
            {
                if (LatDistance(lat, cy) > height * conversion / 2) continue;
                if (Distance(lon, lat, cx, lat) > width * conversion / 2) continue;
                dist = Distance(cx, cy, lon, lat);
            }
            found.Add(new GeoPoint(e.Member, e.Score, lon, lat, dist));
            if (any && found.Count >= count) break;
        }

        if (found.Count == 0 && storeKey == null) return R.EmptyArray;

        if (sort == 1) found = found.OrderBy(p => p.Dist).ToList();
        else if (sort == 2) found = found.OrderByDescending(p => p.Dist).ToList();
        long returned = count == 0 || found.Count < count ? found.Count : count;
        var result = found.Take((int)returned).ToList();

        if (storeKey == null)
        {
            int optionLength = (withDist ? 1 : 0) + (withHash ? 1 : 0) + (withCoords ? 1 : 0);
            var replies = new List<Reply>();
            foreach (var p in result)
            {
                if (optionLength == 0) { replies.Add(R.Bulk(p.Member)); continue; }
                var item = new List<Reply> { R.Bulk(p.Member) };
                if (withDist) item.Add(R.Bulk(FormatDistance(p.Dist / conversion)));
                if (withHash) item.Add(R.Int((long)p.Score));
                if (withCoords) item.Add(R.Arr(HumanDouble(p.Lon), HumanDouble(p.Lat)));
                replies.Add(R.Arr(item));
            }
            return R.Arr(replies);
        }

        if (result.Count > 0)
        {
            var z = new RZSet();
            foreach (var p in result) z.Add(p.Member, storeDist ? p.Dist / conversion : p.Score);
            ctx.Db.Set(storeKey, z);
            ctx.Notify(NotifyFlags.ZSet, geosearch ? "geosearchstore" : "georadiusstore", storeKey);
        }
        else if (ctx.Db.Delete(storeKey))
        {
            ctx.Notify(NotifyFlags.Generic, "del", storeKey);
        }
        return R.Int(result.Count);
    }
}
