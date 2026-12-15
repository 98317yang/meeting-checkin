namespace MeetingCheckin;

// 簽到、簽退的時間規則（分鐘數在 appsettings.json 的 SignIn 設定）
public static class SignInRule
{
    // 開始前幾分鐘開放簽到
    public static int OpenMinutesBeforeStart { get; set; }

    // 結束後幾分鐘內還能簽退
    public static int CloseMinutesAfterEnd { get; set; } = 30;

    // 不能簽到／簽退時回傳原因，可以的話回傳 null
    public static string? CheckTime(string action, DateTime start, DateTime end, DateTime now)
    {
        var openAt = start.AddMinutes(-OpenMinutesBeforeStart);
        var closeAt = end.AddMinutes(CloseMinutesAfterEnd);
        return action switch
        {
            "signin" when now < openAt => $"本會議將於 {openAt:yyyy/MM/dd HH:mm} 開放簽到。",
            "signin" when now > end => "本會議已結束，無法再簽到。",
            "signout" when now > closeAt => $"本會議簽退已於 {closeAt:yyyy/MM/dd HH:mm} 截止。",
            _ => null
        };
    }
}
