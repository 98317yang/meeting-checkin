namespace MeetingCheckin;

internal static class Db
{
    internal static string GetConnection(IConfiguration configuration, string name)
    {
        var value = configuration.GetConnectionString(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"尚未設定 {name} 連線字串");
        return value;
    }

    internal static string Output(SqlParameter parameter) =>
        parameter.Value is null or DBNull ? "" : Convert.ToString(parameter.Value)?.Trim() ?? "";

    internal static object DbValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    // 寫一筆簽到修改紀錄（action：I 新增、U 修改、D 刪除）
    internal static async Task AddSignLog(SqlConnection connection, SqlTransaction tx, int participantId, string action,
        DateTime? oldIn, DateTime? oldOut, string? oldProxy,
        DateTime? newIn, DateTime? newOut, string? newProxy,
        string? user, string source)
    {
        await using var command = new SqlCommand("""
            INSERT dbo.MeetingAttendanceLog
                (ParticipantID, Action, OldSignInTime, OldSignOutTime, OldProxyUser,
                 NewSignInTime, NewSignOutTime, NewProxyUser, ModifyUser, Source)
            VALUES
                (@ParticipantID, @Action, @OldIn, @OldOut, @OldProxy,
                 @NewIn, @NewOut, @NewProxy, @User, @Source);
            """, connection, tx);
        command.Parameters.Add("@ParticipantID", SqlDbType.Int).Value = participantId;
        command.Parameters.Add("@Action", SqlDbType.Char, 1).Value = action;
        command.Parameters.Add("@OldIn", SqlDbType.DateTime2).Value = (object?)oldIn ?? DBNull.Value;
        command.Parameters.Add("@OldOut", SqlDbType.DateTime2).Value = (object?)oldOut ?? DBNull.Value;
        command.Parameters.Add("@OldProxy", SqlDbType.VarChar, 20).Value = DbValue(oldProxy);
        command.Parameters.Add("@NewIn", SqlDbType.DateTime2).Value = (object?)newIn ?? DBNull.Value;
        command.Parameters.Add("@NewOut", SqlDbType.DateTime2).Value = (object?)newOut ?? DBNull.Value;
        command.Parameters.Add("@NewProxy", SqlDbType.VarChar, 20).Value = DbValue(newProxy);
        command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = DbValue(user);
        command.Parameters.Add("@Source", SqlDbType.NVarChar, 20).Value = source;
        await command.ExecuteNonQueryAsync();
    }

    internal static string GetErrorMessage(Exception exception)
    {
        if (exception is SqlException sqlException)
        {
            if (sqlException.Number >= 50000)
                return sqlException.Message;
            // 2601、2627：重複資料
            if (sqlException.Number is 2601 or 2627)
                return "這筆資料已經存在，請重新整理後再試。";
            // 547：違反外鍵或 CHECK
            if (sqlException.Number == 547)
                return "資料不符合系統規則，請重新整理後再試。";
            return "系統暫時無法處理，請稍後再試。";
        }

        // 程式自己丟的錯誤訊息可以直接顯示，其他的不要把內部訊息回傳給使用者
        return exception is InvalidOperationException or ArgumentException
            ? exception.Message
            : "系統暫時無法處理，請稍後再試。";
    }

    internal static async Task<string> GetLocationName(SqlConnection connection, int locationType, string? roomId, string? customLocation)
    {
        if (locationType == 0) return "無";
        if (locationType == 2)
            return string.IsNullOrWhiteSpace(customLocation) ? "無" : customLocation.Trim();
        if (string.IsNullOrWhiteSpace(roomId)) return "無";

        await using var command = new SqlCommand("SELECT RoomName FROM dbo.RoomInfo WHERE RoomID = @RoomID", connection);
        command.Parameters.Add("@RoomID", SqlDbType.NVarChar, 20).Value = roomId.Trim();
        var value = Convert.ToString(await command.ExecuteScalarAsync())?.Trim();
        return string.IsNullOrWhiteSpace(value) ? "無" : value;
    }
}
