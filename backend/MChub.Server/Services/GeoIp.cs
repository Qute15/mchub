using System.Net;
using IP2Region.Net.Abstractions;
using IP2Region.Net.XDB;

namespace MChub.Server.Services;

/// <summary>IP 归属地查询（ip2region 离线库）：用于境外 IP 三振判定；库缺失或查询失败时按「无法判定」处理（不误伤）。</summary>
public static class GeoIp
{
    private static ISearcher? _searcher;
    private static bool _initialized;
    private static readonly object Gate = new();

    public static bool IsReady => _searcher is not null;

    public static void Init(string? dbPath)
    {
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                if (!string.IsNullOrWhiteSpace(dbPath) && File.Exists(dbPath))
                {
                    _searcher = new Searcher(CachePolicy.Content, dbPath);
                }
            }
            catch
            {
                _searcher = null;
            }
        }
    }

    /// <summary>返回 ip2region 的 region 串，例如「中国|0|广东省|深圳市|电信」；失败返回 null。</summary>
    public static string? Search(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip) || _searcher is null) return null;
        if (!IPAddress.TryParse(ip.Trim(), out var addr)) return null;
        if (IPAddress.IsLoopback(addr)) return null;
        try
        {
            return _searcher.Search(addr.ToString());
        }
        catch
        {
            return null;
        }
    }

    /// <summary>是否为境外 / 非中国大陆（含港澳台）IP；内网与无法判定返回 false。</summary>
    public static bool IsOverseas(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return false;
        if (IsInternal(ip)) return false;
        var region = Search(ip);
        if (string.IsNullOrWhiteSpace(region)) return false;
        return !region.StartsWith("中国", StringComparison.Ordinal);
    }

    /// <summary>回环 / 内网 / 链路本地地址（不做境外判定，也不做 IP 封禁）。</summary>
    public static bool IsInternal(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return true;
        if (!IPAddress.TryParse(ip.Trim(), out var addr)) return true;
        if (IPAddress.IsLoopback(addr)) return true;
        if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = addr.GetAddressBytes();
            if (b[0] == 10) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 127) return true;
            if (b[0] == 0) return true;
            return false;
        }
        if (addr.IsIPv6LinkLocal || addr.IsIPv6SiteLocal) return true;
        var bytes = addr.GetAddressBytes();
        if ((bytes[0] & 0xFE) == 0xFC) return true; // fc00::/7
        if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return true; // fe80::/10
        return false;
    }
}
