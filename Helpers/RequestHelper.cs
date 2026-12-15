namespace MeetingCheckin;

internal static class RequestHelper
{
    internal static string GetLiffUrl(IConfiguration configuration, HttpRequest request, string token)
    {
        var encodedToken = Uri.EscapeDataString(token.Trim());
        var liffId = configuration["LineLiff:LiffId"];
        if (!string.IsNullOrWhiteSpace(liffId))
            return $"https://liff.line.me/{liffId.Trim()}?type=meeting&token={encodedToken}";

        // No LIFF configured (local demo): point the QR code straight at the mobile entry page.
        var baseUrl = configuration["PublicBaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl))
            baseUrl = $"{request.Scheme}://{request.Host}";
        return $"{baseUrl.TrimEnd('/')}/liff-entry.html?type=meeting&token={encodedToken}";
    }

    internal const string EmployeeNoClaim = "EmployeeNo";

    // 目前登入者的員工編號（來自登入 cookie）。
    internal static string GetUserId(ClaimsPrincipal principal) =>
        principal.FindFirstValue(EmployeeNoClaim)?.Trim() ?? "";

    // 本機直接連線：來源是本機，且沒有經過反向代理（ngrok 會加上 X-Forwarded-For，並保留原本的 Host）。
    internal static bool IsLocalRequest(HttpContext context)
    {
        var ip = context.Connection.RemoteIpAddress;
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (!IPAddress.IsLoopback(ip)) return false;

        var headers = context.Request.Headers;
        if (headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("X-Forwarded-Host") || headers.ContainsKey("Forwarded"))
            return false;

        var host = context.Request.Host.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host is "127.0.0.1" or "::1" or "[::1]";
    }

    // 院內電腦判斷結果，以 IP 暫存，不用每個請求都查 DNS
    private static readonly ConcurrentDictionary<string, bool> _hospitalPcCache = new();

    // 只有院內電腦可以使用管理功能：IP 在允許的網段，電腦名稱也要符合醫院的命名規則
    internal static async Task<bool> IsHospitalPcAsync(HttpContext context, IWebHostEnvironment environment)
    {
        var intranet = context.RequestServices.GetRequiredService<IConfiguration>().GetSection("Intranet");
        if (!intranet.GetValue<bool>("Enabled"))
            return true;

        var remoteIp = context.Connection.RemoteIpAddress;
        if (remoteIp is null)
            return false;
        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        if (environment.IsDevelopment() && IsLocalRequest(context))
            return true;

        var ip = remoteIp.ToString();
        var allowedPrefixes = intranet.GetSection("AllowedIpPrefixes").Get<string[]>() ?? [];
        if (!allowedPrefixes.Any(prefix => ip.StartsWith(prefix)))
            return false;

        var pattern = intranet["ComputerNamePattern"];
        if (string.IsNullOrWhiteSpace(pattern))
            return true;

        if (_hospitalPcCache.TryGetValue(ip, out var cached))
            return cached;

        var isHospitalPc = false;
        try
        {
            var host = await Dns.GetHostEntryAsync(remoteIp).WaitAsync(TimeSpan.FromSeconds(3));
            var computerName = host.HostName.Split('.')[0];
            isHospitalPc = Regex.IsMatch(computerName, pattern, RegexOptions.IgnoreCase);
        }
        catch (Exception)
        {
            // 查不到電腦名稱就當作不是院內電腦
        }

        _hospitalPcCache[ip] = isHospitalPc;
        return isHospitalPc;
    }

    private static readonly HashSet<string> PublicFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "/liff-entry.html",
        "/mobile-checkin.html",
        "/css/app.css",
        "/js/app.js",
        "/js/liff-entry.js",
        "/js/mobile-checkin.js",
    };

    internal static bool IsPublicPath(PathString path)
    {
        var value = path.Value ?? "";

        // 外網只提供 LINE / LIFF 手機簽到流程與必要靜態資源。
        // 只開放手機簽到用到的頁面與檔案；電腦端頁面的 JS 不在清單內。
        if (PublicFiles.Contains(value) || value.StartsWith("/assets/", StringComparison.OrdinalIgnoreCase))
            return true;

        if (value.Equals("/api/liff/meeting/authorize", StringComparison.OrdinalIgnoreCase))
            return true;

        if (value.StartsWith("/api/meetings/by-token/", StringComparison.OrdinalIgnoreCase))
            return true;

        // 手機本人簽到 / 簽退 / 代簽 / 讀本人簽到狀態。
        if (Regex.IsMatch(value, @"^/api/meetings/[^/]+/my-attendance$", RegexOptions.IgnoreCase))
            return true;

        if (Regex.IsMatch(value, @"^/api/meetings/[^/]+/guest-profile$", RegexOptions.IgnoreCase))
            return true;

        if (Regex.IsMatch(value, @"^/api/meetings/[^/]+/attendance/(signin|signout|proxy)$", RegexOptions.IgnoreCase))
            return true;

        return false;
    }

}
