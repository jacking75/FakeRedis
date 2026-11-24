using DummyRedis.Commands;

namespace DummyRedis.Tests;

public class GeoTests : IDisposable
{
    private readonly TestServer _srv = new();
    private readonly RespClient _c;

    private const string PalermoLon = "13.36138933897018433", PalermoLat = "38.11555639549629859";
    private const string CataniaLon = "15.08726745843887329", CataniaLat = "37.50266842333162032";

    public GeoTests()
    {
        _c = _srv.Client();
        Assert.Equal(":2", _c.Call("GEOADD", "Sicily", "13.361389", "38.115556", "Palermo", "15.087269", "37.502669", "Catania"));
    }

    public void Dispose() { _c.Dispose(); _srv.Dispose(); }

    [Fact]
    public void ScoresAreRedisGeohashes()
    {
        Assert.Equal(3479099956230698UL, GeoCommands.EncodeScore(13.361389, 38.115556));
        Assert.Equal(3479447370796909UL, GeoCommands.EncodeScore(15.087269, 37.502669));
        Assert.Equal("[[Palermo, :3479099956230698], [Catania, :3479447370796909]]",
            _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYRADIUS", "500", "km", "WITHHASH"));
        Assert.Equal("+zset", _c.Call("TYPE", "Sicily"));
    }

    [Fact]
    public void GeoPos()
    {
        Assert.Equal($"[[{PalermoLon}, {PalermoLat}], [{CataniaLon}, {CataniaLat}], (nilarray)]",
            _c.Call("GEOPOS", "Sicily", "Palermo", "Catania", "NonExisting"));
        Assert.Equal("[(nilarray)]", _c.Call("GEOPOS", "nokey", "x"));
        Assert.Equal("[]", _c.Call("GEOPOS", "Sicily"));
        _c.Call("HELLO", "3");
        Assert.Equal($"[[,{PalermoLon}, ,{PalermoLat}], (null)]", _c.Call("GEOPOS", "Sicily", "Palermo", "NonExisting"));
    }

    [Fact]
    public void GeoDist()
    {
        Assert.Equal("166274.1516", _c.Call("GEODIST", "Sicily", "Palermo", "Catania"));
        Assert.Equal("166.2742", _c.Call("GEODIST", "Sicily", "Palermo", "Catania", "km"));
        Assert.Equal("103.3182", _c.Call("GEODIST", "Sicily", "Palermo", "Catania", "MI"));
        Assert.Equal("545518.8700", _c.Call("GEODIST", "Sicily", "Palermo", "Catania", "ft"));
        Assert.Equal("0.0000", _c.Call("GEODIST", "Sicily", "Palermo", "Palermo"));
        Assert.Equal("(nil)", _c.Call("GEODIST", "Sicily", "Foo", "Bar"));
        Assert.Equal("(nil)", _c.Call("GEODIST", "nokey", "Foo", "Bar"));
        Assert.Equal("-ERR unsupported unit provided. please use M, KM, FT, MI", _c.Call("GEODIST", "Sicily", "Palermo", "Catania", "yd"));
        Assert.Equal("-ERR syntax error", _c.Call("GEODIST", "Sicily", "Palermo", "Catania", "km", "x"));
    }

    [Fact]
    public void GeoHash()
    {
        Assert.Equal("[sqc8b49rny0, sqdtr74hyu0, (nil)]", _c.Call("GEOHASH", "Sicily", "Palermo", "Catania", "x"));
        Assert.Equal("[(nil)]", _c.Call("GEOHASH", "nokey", "x"));
    }

    [Fact]
    public void GeoAddOptionsAndErrors()
    {
        Assert.Equal(":0", _c.Call("GEOADD", "Sicily", "13.361389", "38.115556", "Palermo"));
        Assert.Equal(":0", _c.Call("GEOADD", "Sicily", "CH", "13.361389", "38.115556", "Palermo"));
        Assert.Equal(":1", _c.Call("GEOADD", "Sicily", "CH", "13.5", "38.1", "Palermo"));
        Assert.Equal(":0", _c.Call("GEOADD", "Sicily", "NX", "13.361389", "38.115556", "Palermo"));
        Assert.Equal(":0", _c.Call("GEOADD", "Sicily", "XX", "1", "1", "NewOne"));
        Assert.Equal("[(nilarray)]", _c.Call("GEOPOS", "Sicily", "NewOne"));
        Assert.Equal(":1", _c.Call("GEOADD", "Sicily", "XX", "CH", "13.361389", "38.115556", "Palermo"));
        Assert.Equal(":0", _c.Call("GEOADD", "nokey", "XX", "1", "1", "a"));
        Assert.Equal(":0", _c.Call("EXISTS", "nokey"));
        Assert.Equal("-ERR syntax error", _c.Call("GEOADD", "Sicily", "NX", "XX", "1", "1", "a"));
        Assert.Equal("-ERR syntax error", _c.Call("GEOADD", "Sicily", "1", "1", "a", "2"));
        Assert.Equal("-ERR invalid longitude,latitude pair 200.000000,100.000000", _c.Call("GEOADD", "Sicily", "200", "100", "a"));
        Assert.Equal("-ERR invalid longitude,latitude pair 10.000000,86.000000", _c.Call("GEOADD", "Sicily", "10", "86", "a"));
        Assert.Equal("-ERR value is not a valid float", _c.Call("GEOADD", "Sicily", "x", "1", "a"));
        Assert.Equal("-ERR wrong number of arguments for 'geoadd' command", _c.Call("GEOADD", "Sicily", "1", "1"));
    }

    [Fact]
    public void GeoRadius()
    {
        Assert.Equal("[[Palermo, 190.4424], [Catania, 56.4413]]", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "WITHDIST"));
        Assert.Equal($"[[Palermo, [{PalermoLon}, {PalermoLat}]], [Catania, [{CataniaLon}, {CataniaLat}]]]",
            _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "WITHCOORD"));
        Assert.Equal($"[[Palermo, 190.4424, [{PalermoLon}, {PalermoLat}]], [Catania, 56.4413, [{CataniaLon}, {CataniaLat}]]]",
            _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "WITHDIST", "WITHCOORD"));
        Assert.Equal("[Catania]", _c.Call("GEORADIUS", "Sicily", "15", "37", "100", "km"));
        Assert.Equal("[Palermo, Catania]", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km"));
        Assert.Equal("[Catania, Palermo]", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "ASC"));
        Assert.Equal("[Palermo, Catania]", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "DESC"));
        Assert.Equal("[Catania]", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "COUNT", "1"));
        Assert.Equal("[Palermo]", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "COUNT", "1", "ANY"));
        Assert.Equal("[[Catania, 56.4413, :3479447370796909]]", _c.Call("GEORADIUS_RO", "Sicily", "15", "37", "100", "km", "WITHDIST", "WITHHASH"));
        Assert.Equal("[]", _c.Call("GEORADIUS", "nokey", "15", "37", "100", "km"));
        Assert.Equal("[]", _c.Call("GEORADIUS", "Sicily", "0", "0", "1", "km"));

        Assert.Equal("-ERR COUNT must be > 0", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "COUNT", "0"));
        Assert.Equal("-ERR the ANY argument requires COUNT argument", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "ANY"));
        Assert.Equal("-ERR radius cannot be negative", _c.Call("GEORADIUS", "Sicily", "15", "37", "-1", "km"));
        Assert.Equal("-ERR need numeric radius", _c.Call("GEORADIUS", "Sicily", "15", "37", "x", "km"));
        Assert.Equal("-ERR syntax error", _c.Call("GEORADIUS_RO", "Sicily", "15", "37", "200", "km", "STORE", "dst"));
        Assert.Equal("-ERR STORE option in GEORADIUS is not compatible with WITHDIST, WITHHASH and WITHCOORD options",
            _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "WITHDIST", "STORE", "dst"));
    }

    [Fact]
    public void GeoRadiusByMember()
    {
        _c.Call("GEOADD", "Sicily", "13.583333", "37.316667", "Agrigento");
        Assert.Equal("[Agrigento, Palermo]", _c.Call("GEORADIUSBYMEMBER", "Sicily", "Agrigento", "100", "km"));
        Assert.Equal("[[Agrigento, 0.0000], [Palermo, 90.9778]]", _c.Call("GEORADIUSBYMEMBER_RO", "Sicily", "Agrigento", "100", "km", "WITHDIST", "ASC"));
        Assert.Equal("-ERR could not decode requested zset member", _c.Call("GEORADIUSBYMEMBER", "Sicily", "Nope", "100", "km"));
        Assert.Equal("[]", _c.Call("GEORADIUSBYMEMBER", "nokey", "Nope", "100", "km"));
    }

    [Fact]
    public void GeoSearch()
    {
        _c.Call("GEOADD", "Sicily", "12.758489", "38.788135", "edge1", "17.241510", "38.788135", "edge2");
        Assert.Equal("[Catania, Palermo]", _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYRADIUS", "200", "km", "ASC"));
        Assert.Equal("[[Catania, 56.4413], [Palermo, 190.4424], [edge2, 279.7403], [edge1, 279.7405]]",
            _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYBOX", "400", "400", "km", "ASC", "WITHDIST"));
        Assert.Equal($"[[Catania, 56.4413, :3479447370796909, [{CataniaLon}, {CataniaLat}]]]",
            _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYBOX", "400", "400", "km", "ASC", "WITHCOORD", "WITHDIST", "WITHHASH", "COUNT", "1"));
        Assert.Equal("[Palermo, edge1, Catania]", _c.Call("GEOSEARCH", "Sicily", "FROMMEMBER", "Palermo", "BYRADIUS", "200", "km", "ASC"));
        Assert.Equal("[]", _c.Call("GEOSEARCH", "nokey", "FROMMEMBER", "Palermo", "BYRADIUS", "200", "km"));

        Assert.Equal("-ERR exactly one of FROMMEMBER or FROMLONLAT can be specified for GEOSEARCH", _c.Call("GEOSEARCH", "Sicily", "BYRADIUS", "200", "km", "ASC", "WITHDIST"));
        Assert.Equal("-ERR exactly one of BYRADIUS and BYBOX can be specified for geosearch", _c.Call("geosearch", "Sicily", "FROMLONLAT", "15", "37", "ASC", "WITHDIST"));
        Assert.Equal("-ERR syntax error", _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "FROMMEMBER", "Palermo", "BYRADIUS", "1", "km"));
        Assert.Equal("-ERR syntax error", _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYRADIUS", "1", "km", "STORE", "x"));
        Assert.Equal("-ERR could not decode requested zset member", _c.Call("GEOSEARCH", "Sicily", "FROMMEMBER", "Nope", "BYRADIUS", "1", "km"));
        Assert.Equal("-ERR height or width cannot be negative", _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYBOX", "-1", "1", "km"));
        Assert.Equal("-ERR unsupported unit provided. please use M, KM, FT, MI", _c.Call("GEOSEARCH", "Sicily", "FROMLONLAT", "15", "37", "BYBOX", "1", "1", "yd"));
    }

    [Fact]
    public void GeoSearchStoreAndRadiusStore()
    {
        Assert.Equal(":2", _c.Call("GEOSEARCHSTORE", "dst", "Sicily", "FROMLONLAT", "15", "37", "BYRADIUS", "200", "km"));
        Assert.Equal("+zset", _c.Call("TYPE", "dst"));
        Assert.Equal($"[[{PalermoLon}, {PalermoLat}]]", _c.Call("GEOPOS", "dst", "Palermo"));
        Assert.Equal(":1", _c.Call("GEOSEARCHSTORE", "dst2", "Sicily", "FROMLONLAT", "15", "37", "BYRADIUS", "200", "km", "ASC", "COUNT", "1", "STOREDIST"));
        // stored score is the distance in km
        Assert.Equal("[[Catania, 56.4413]]", _c.Call("GEORADIUS", "Sicily", "15", "37", "100", "km", "WITHDIST"));
        Assert.Equal(":2", _c.Call("GEORADIUS", "Sicily", "15", "37", "200", "km", "STORE", "dst3"));
        Assert.Equal(":2", _c.Call("GEORADIUSBYMEMBER", "Sicily", "Palermo", "200", "km", "STOREDIST", "dst4"));
        Assert.Equal("-ERR GEOSEARCHSTORE is not compatible with WITHDIST, WITHHASH and WITHCOORD options",
            _c.Call("GEOSEARCHSTORE", "dst", "Sicily", "FROMLONLAT", "15", "37", "BYRADIUS", "200", "km", "WITHDIST"));
        // empty result deletes destination
        Assert.Equal(":0", _c.Call("GEOSEARCHSTORE", "dst", "Sicily", "FROMLONLAT", "0", "0", "BYRADIUS", "1", "km"));
        Assert.Equal(":0", _c.Call("EXISTS", "dst"));
        Assert.Equal(":0", _c.Call("GEOSEARCHSTORE", "dst3", "nokey", "FROMLONLAT", "0", "0", "BYRADIUS", "1", "km"));
        Assert.Equal(":0", _c.Call("EXISTS", "dst3"));
    }

    [Fact]
    public void Formatting()
    {
        Assert.Equal("13.36138933897018433", GeoCommands.FormatHumanLongDouble(13.36138933897018433));
        Assert.Equal("1", GeoCommands.FormatHumanLongDouble(1.0));
        Assert.Equal("-0.5", GeoCommands.FormatHumanLongDouble(-0.5));
        Assert.Equal("0", GeoCommands.FormatHumanLongDouble(-0.0));
        Assert.Equal("0.10000000000000001", GeoCommands.FormatHumanLongDouble(0.1));
        Assert.Equal("190.4424", GeoCommands.FormatDistance(190.44242984775784));
        Assert.Equal("0.0000", GeoCommands.FormatDistance(0));
    }
}
