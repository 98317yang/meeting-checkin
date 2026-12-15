namespace MeetingCheckin;

// 台北時間，主機不在台灣時區也不會差 8 小時
public static class TaipeiTime
{
    public static TimeZoneInfo TimeZone { get; set; } = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");

    // 測試時可以換成固定時間
    public static Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    public static DateTime Now => TimeZoneInfo.ConvertTime(UtcNow(), TimeZone).DateTime;
}
