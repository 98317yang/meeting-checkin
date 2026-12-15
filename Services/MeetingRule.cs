namespace MeetingCheckin;

// 修改、刪除會議的限制，違反時回傳錯誤訊息，沒問題回傳 null
public static class MeetingRule
{
    // 版本不同代表打開編輯頁之後有人存過
    public static string? CheckVersion(string? submittedVersion, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(submittedVersion))
            return "編輯頁版本過舊，請重新整理後再儲存。";
        return submittedVersion == currentVersion
            ? null
            : "這場會議在您開啟後已被其他人修改，本次未儲存。請重新整理後再編輯。";
    }

    public static bool HasEnded(DateTime originalEnd, DateTime now) => now > originalEnd;

    // 有人簽到後不能改日期；會議結束後不能改主持人和開放設定
    public static string? CheckMeetingFields(
        bool hasAttendance,
        DateTime originalStart,
        DateTime originalEnd,
        IReadOnlyList<string?> originalHosts,
        bool originalWalkIn,
        DateTime newStart,
        IReadOnlyList<string?> newHosts,
        bool newWalkIn,
        DateTime now)
    {
        if (hasAttendance && newStart.Date != originalStart.Date)
            return "已有人簽到，不能修改會議日期。";

        if (!HasEnded(originalEnd, now))
            return null;

        static string Norm(string? value) => value?.Trim() ?? "";
        if (!originalHosts.Select(Norm).SequenceEqual(newHosts.Select(Norm), StringComparer.OrdinalIgnoreCase))
            return "會議已結束，不能修改主持人。";
        if (originalWalkIn != newWalkIn)
            return "會議已結束，不能修改是否開放非名單人員加入。";
        return null;
    }

    // 會議結束後名單不能再改
    public static string? CheckInvitedList(bool meetingEnded, IReadOnlySet<string> existingInvited, IReadOnlySet<string> submittedInvited) =>
        meetingEnded && !submittedInvited.SetEquals(existingInvited) ? "會議已結束，不能修改參與名單。" : null;

    // 只有建立者能刪，有人簽到就不能刪
    public static bool CanDelete(bool isCreator, bool hasAttendance) => isCreator && !hasAttendance;
}
