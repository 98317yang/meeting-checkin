namespace MeetingCheckin;

// 手機掃 QR Code 進來後拿到的簽到憑證（放在 X-Meeting-Session 標頭），用 DataProtection 加密
internal static class MobileSession
{
    private const string Purpose = "MeetingCheckin.MobileSession";

    internal static string Create(IDataProtectionProvider provider, bool isGuest, string id, string meetingNo, string qrToken,
        DateTime meetingEnd, string? guestName = null, string? guestOrg = null, string? guestTitle = null)
    {
        // 最多用到會議結束後 7 天。能不能簽到每次還是用資料庫裡的會議時間判斷
        var limit = meetingEnd.AddMinutes(SignInRule.CloseMinutesAfterEnd).AddDays(7);
        var expiresAt = new DateTimeOffset(DateTime.SpecifyKind(limit, DateTimeKind.Unspecified), TaipeiTime.TimeZone.GetUtcOffset(limit)).ToUnixTimeSeconds();

        var data = new MobileSessionData(isGuest, id.Trim(), guestName?.Trim() ?? "", guestOrg?.Trim() ?? "",
            guestTitle?.Trim() ?? "", meetingNo.Trim(), qrToken.Trim(), expiresAt);
        return provider.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(data));
    }

    internal static MobileSessionData? Read(HttpRequest request, IDataProtectionProvider provider)
    {
        var value = request.Headers["X-Meeting-Session"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            var data = JsonSerializer.Deserialize<MobileSessionData>(provider.CreateProtector(Purpose).Unprotect(value));
            if (data == null || data.ExpiresAt <= TaipeiTime.UtcNow().ToUnixTimeSeconds())
                return null;
            return data;
        }
        catch (Exception)
        {
            // 解不開就是無效或被改過的憑證
            return null;
        }
    }

    // 讀出憑證，並確認是這場會議的、QR Code 沒換過、會議還沒結束
    internal static async Task<(MobileSessionData? Session, IResult? Problem)> ReadForMeetingAsync(
        HttpRequest request, IDataProtectionProvider provider, IConfiguration configuration, string meetingNo)
    {
        var session = Read(request, provider);
        if (session == null || session.MeetingNo != meetingNo.Trim())
            return (null, SessionExpired());
        if (await CheckAsync(session, configuration) is { } problem)
            return (null, problem);
        return (session, null);
    }

    // 主持人重新產生 QR Code 後，舊的憑證就不能用；會議時間延長也會跟著延長
    internal static async Task<IResult?> CheckAsync(MobileSessionData session, IConfiguration configuration)
    {
        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT qr_token, end_time FROM dbo.meeting WHERE meeting_no = @MeetingNo AND deleted = 0", connection);
        command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = session.MeetingNo;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            return SessionExpired();
        if (reader["qr_token"].ToString() != session.QrToken)
            return SessionExpired("會議 QR Code 已更新，請重新掃描現場的 QR Code。");
        if (TaipeiTime.Now > Convert.ToDateTime(reader["end_time"]).AddMinutes(SignInRule.CloseMinutesAfterEnd))
            return SessionExpired("會議已結束，簽到與簽退時間已截止。");
        return null;
    }

    internal static IResult SessionExpired(string message = "LINE 會議驗證已失效，請重新掃描會議 QR Code。") =>
        Results.Json(new { success = false, code = "LIFF_SESSION_REQUIRED", message }, statusCode: StatusCodes.Status401Unauthorized);
}
