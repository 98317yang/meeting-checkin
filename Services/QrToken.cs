namespace MeetingCheckin;

internal static class QrToken
{
    // 格式「M- + 32 碼 MD5」沿用醫院原本的規格；猜不到是靠 Guid 的隨機值，MD5 只是轉成固定長度
    internal static string NewToken(string meetingNo)
    {
        var raw = $"{meetingNo}|{Guid.NewGuid():N}";
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(raw));
        return $"M-{Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    internal static async Task<string> NewUniqueTokenAsync(
        SqlConnection connection, SqlTransaction transaction, string meetingNo)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var token = NewToken(meetingNo);
            const string sql = """
                SELECT COUNT(*)
                FROM dbo.meeting WITH (UPDLOCK, HOLDLOCK)
                WHERE qr_token = @QrToken;
                """;
            await using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.Add("@QrToken", SqlDbType.VarChar, 100).Value = token;
            if (Convert.ToInt32(await command.ExecuteScalarAsync()) == 0)
                return token;
        }

        throw new InvalidOperationException("無法產生唯一的 QR Code Token，請重新建立會議。");
    }

    internal static string MakeGuestKey(string lineUserId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(lineUserId.Trim()));
        return "G" + Convert.ToHexString(hash).ToLowerInvariant()[..19];
    }

}
