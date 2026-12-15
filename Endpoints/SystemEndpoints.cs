namespace MeetingCheckin;

internal static class SystemEndpoints
{
    public static void MapSystemEndpoints(this WebApplication app)
    {
        // 確認兩個資料庫都連得上（不用登入，所以不回傳錯誤細節）
        app.MapGet("/api/health/database", async (IConfiguration configuration, ILogger<Program> logger) =>
        {
            try
            {
                await using var lineDb = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
                await using var meetingDb = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
                await lineDb.OpenAsync();
                await meetingDb.OpenAsync();
                return Results.Ok(new { success = true, message = "資料庫連線正常。" });
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "資料庫連線失敗");
                return Results.Json(new { success = false, message = "資料庫連線失敗。" }, statusCode: 503);
            }
        }).AllowAnonymous();
    }
}
