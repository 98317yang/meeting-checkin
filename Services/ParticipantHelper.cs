namespace MeetingCheckin;

internal static class ParticipantHelper
{
    internal static DateTime CombineDateTime(string date, string time)
    {
        if (!DateTime.TryParse($"{date} {time}", out var value))
        {
            throw new ArgumentException("日期或時間格式不正確。");
        }

        return value;
    }

    // 名單列在前端的識別值：院內人員用員工編號，訪客用 "G|" + participant_id
    internal static string GetRowKey(int source, object empNo, int participantId) =>
        source == 3 ? $"G|{participantId}" : empNo.ToString()!.Trim();

    // source：1 受邀、2 現場加入、3 訪客
    internal static string SourceName(int source) => source switch
    {
        1 => "invited",
        2 => "walkIn",
        _ => "guest"
    };

    internal static string FormatTime(object value) =>
        value is DBNull ? "" : Convert.ToDateTime(value).ToString("HH:mm");

    // 把前端送回來的 rowKey 換回 participant_id，同時確認這個人在這場會議的名單上
    internal static async Task<int?> FindParticipantId(SqlConnection connection, SqlTransaction tx, string meetingNo, string? rowKey)
    {
        rowKey = rowKey?.Trim() ?? "";
        if (rowKey == "") return null;

        var isGuest = rowKey.StartsWith("G|");
        var guestId = 0;
        if (isGuest && !int.TryParse(rowKey[2..], out guestId))
            return null;

        await using var command = new SqlCommand("""
            SELECT participant_id
            FROM dbo.participant
            WHERE meeting_no = @MeetingNo
              AND ((@IsGuest = 0 AND emp_no = @EmpNo) OR (@IsGuest = 1 AND participant_id = @ParticipantId AND source = 3));
            """, connection, tx);
        command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
        command.Parameters.Add("@IsGuest", SqlDbType.Bit).Value = isGuest;
        command.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = isGuest ? DBNull.Value : rowKey;
        command.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = guestId;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : Convert.ToInt32(value);
    }

    internal static DateTime? ParseAttendanceTime(DateTime date, string? time)
    {
        if (string.IsNullOrWhiteSpace(time)) return null;
        if (!TimeSpan.TryParse(time, out var value))
            throw new InvalidOperationException("簽到或簽退時間格式不正確。");
        return date.Add(value);
    }

    // 訪客在這場會議填過的資料，沒填過是 null
    internal static async Task<(string Name, string Organization, string Title)?> FindGuestProfile(
        SqlConnection connection, string meetingNo, string guestKey)
    {
        await using var command = new SqlCommand("""
            SELECT guest_name, guest_org, guest_title
            FROM dbo.participant
            WHERE meeting_no = @MeetingNo AND guest_key = @GuestKey;
            """, connection);
        command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
        command.Parameters.Add("@GuestKey", SqlDbType.VarChar, 20).Value = guestKey;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return (
            reader["guest_name"].ToString() ?? "",
            reader["guest_org"].ToString() ?? "",
            reader["guest_title"] is DBNull ? "" : reader["guest_title"].ToString() ?? "");
    }

}
