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

    // 寫一筆簽到的修改紀錄，存的是改完之後的內容（刪除時存被刪掉的內容）
    // action：I 新增、U 修改、D 刪除；via：sheet、mobile、proxy
    internal static async Task AddLog(SqlConnection connection, SqlTransaction tx, int participantId, string action,
        DateTime? inTime, DateTime? outTime, string? proxyEmpNo, string? user, string via)
    {
        await using var command = new SqlCommand("""
            INSERT dbo.attendance_log (participant_id, action, in_time, out_time, proxy_emp_no, via, create_user)
            VALUES (@ParticipantId, @Action, @InTime, @OutTime, @ProxyEmpNo, @Via, @User);
            """, connection, tx);
        command.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId;
        command.Parameters.Add("@Action", SqlDbType.Char, 1).Value = action;
        command.Parameters.Add("@InTime", SqlDbType.DateTime2).Value = (object?)inTime ?? DBNull.Value;
        command.Parameters.Add("@OutTime", SqlDbType.DateTime2).Value = (object?)outTime ?? DBNull.Value;
        command.Parameters.Add("@ProxyEmpNo", SqlDbType.VarChar, 20).Value = DbValue(proxyEmpNo);
        command.Parameters.Add("@Via", SqlDbType.VarChar, 10).Value = via;
        command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = DbValue(user);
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

        await using var command = new SqlCommand("SELECT room_name FROM dbo.room WHERE room_id = @RoomId", connection);
        command.Parameters.Add("@RoomId", SqlDbType.NVarChar, 20).Value = roomId.Trim();
        var value = Convert.ToString(await command.ExecuteScalarAsync())?.Trim();
        return string.IsNullOrWhiteSpace(value) ? "無" : value;
    }
}
