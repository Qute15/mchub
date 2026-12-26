namespace MChub.Server.Services;

/// <summary>MD3 官方系统账号（站内邮箱可收发、交友广场大群群主、不可登录）。</summary>
public static class OfficialAccount
{
    public const string Username = "MD3官方";
    public const string DisplayName = "MD3官方";
    public const string Email = "md3@mchub.local";
    public const string Address = "md3-0@mchub.local";
    public const string PlazaName = "交友广场";

    /// <summary>站内邮箱地址：md3-&lt;UID&gt;@mchub.local。</summary>
    public static string AddressOf(int uid) => $"md3-{uid}@mchub.local";

    public static bool IsOfficialAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        var a = address.Trim();
        return a.Equals(Address, StringComparison.OrdinalIgnoreCase)
            || a.Equals(Email, StringComparison.OrdinalIgnoreCase);
    }
}
