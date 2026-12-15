var builder = WebApplication.CreateBuilder(args);
// 手機簽到憑證的加密金鑰存在檔案裡，重新部署後已掃碼的人不用重掃
var keysPath = builder.Configuration["DataProtection:KeysPath"];
builder.Services.AddDataProtection()
    .SetApplicationName("MeetingCheckin")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.GetFullPath(
        string.IsNullOrWhiteSpace(keysPath) ? "keys" : keysPath, builder.Environment.ContentRootPath)));
builder.Services.AddResponseCompression(options => options.EnableForHttps = true);
builder.Services.AddHttpClient();

// 電腦版用 HttpOnly cookie 登入，API 只從 cookie 拿員工編號
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "MeetingCheckin.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        // 和前端閒置 90 分鐘登出一致
        options.ExpireTimeSpan = TimeSpan.FromMinutes(90);
        options.SlidingExpiration = true;
        // API 不轉址，直接回 401 / 403
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return context.Response.WriteAsJsonAsync(new { success = false, code = "UNAUTHENTICATED", message = "登入已逾時，請重新登入。" });
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsJsonAsync(new { success = false, code = "FORBIDDEN", message = "您沒有權限執行此操作。" });
        };
    });
// 預設都要登入，不用登入的 API 自己加 AllowAnonymous，忘了加也不會不小心對外開放
builder.Services.AddAuthorization(options =>
    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
var app = builder.Build();

SignInRule.OpenMinutesBeforeStart = Math.Clamp(app.Configuration.GetValue("SignIn:OpenMinutesBeforeStart", 0), 0, 240);
SignInRule.CloseMinutesAfterEnd = Math.Clamp(app.Configuration.GetValue("SignIn:CloseMinutesAfterEnd", 30), 0, 240);

app.UseResponseCompression();

// /api/dev/* 可以直接指定員工編號，只能在本機用（經過 ngrok 的請求也要擋掉）
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/dev") && !RequestHelper.IsLocalRequest(context))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }
    await next();
});

app.Use(async (context, next) =>
{
    var path = context.Request.Path;

    // 手機簽到流程在外網也能用
    if (RequestHelper.IsPublicPath(path))
    {
        await next();
        return;
    }

    if (await RequestHelper.IsHospitalPcAsync(context, app.Environment))
    {
        await next();
        return;
    }

    if (path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new
        {
            success = false,
            code = "INTRANET_ONLY",
            message = "此管理功能僅限院內網路使用。"
        });
        return;
    }

    // 外網開管理頁面時顯示說明
    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.WriteAsync("""
<!doctype html>
<html lang="zh-Hant">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width,initial-scale=1">
  <title>會議簽到系統</title>
  <style>
    body{margin:0;font-family:system-ui,-apple-system,"Segoe UI","Noto Sans TC",sans-serif;background:#f7f4f2;color:#332b29}
    main{min-height:100vh;display:grid;place-items:center;padding:24px}
    section{max-width:520px;background:#fff;border:1px solid #eadfda;border-radius:18px;padding:32px;box-shadow:0 12px 32px rgba(70,40,35,.08);text-align:center}
    h1{margin:0 0 12px;font-size:24px;color:#a8222c}
    p{margin:0;line-height:1.8;color:#665b57}
  </style>
</head>
<body>
  <main>
    <section>
      <h1>此管理系統僅限院內網路使用</h1>
      <p>如需進行會議簽到，請使用會議現場 QR Code 進入 LINE 簽到流程。</p>
    </section>
  </main>
</body>
</html>
""");
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        // LINE 內建瀏覽器很會快取 HTML，一律不快取
        if (context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            context.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, max-age=0";
            context.Context.Response.Headers.Pragma = "no-cache";
            context.Context.Response.Headers.Expires = "0";
        }
        else
        {
            var extension = Path.GetExtension(context.File.Name).ToLowerInvariant();
            // JS、CSS 每次都確認有沒有新版（沒變只回 304）
            if (extension is ".js" or ".css")
                context.Context.Response.Headers.CacheControl = "no-cache";
            else if (extension is ".png" or ".jpg" or ".jpeg" or ".webp")
                context.Context.Response.Headers.CacheControl = "public, max-age=604800";
        }
    }
});

// 放在靜態檔案後面：頁面不用登入就能載入，API 才檢查
app.UseAuthentication();
app.UseAuthorization();

app.MapSystemEndpoints();
app.MapAuthEndpoints();
app.MapDirectoryEndpoints();
app.MapLineEndpoints();
app.MapQrEndpoints();
app.MapMeetingEndpoints();
app.MapAttendanceEndpoints();

app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsJsonAsync(new
        {
            success = false,
            code = "API_NOT_FOUND",
            message = $"找不到 API：{context.Request.Path}"
        });
        return;
    }

    // SendFileAsync 不會帶 Content-Type，不指定中文會亂碼
    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.SendFileAsync(
        Path.Combine(app.Environment.WebRootPath, "index.html"));
})
// 回傳的是登入頁，所以不能要求登入
.AllowAnonymous();
app.Run();

// 給整合測試用
public partial class Program;
