namespace MeetingCheckin.Tests;

public class AttendanceSummaryTests
{
    private static SheetMeeting Meeting(bool walkIn) =>
        new("2026110001", "測試會議", "", "2026-11-20", "09:00", "10:00", "無", [], walkIn, 0);

    private static SheetRow Row(string source, string signIn) =>
        new("", "", "", "", "", source, signIn, "", "", "", "", "", "");

    [Fact]
    public void FixedList_CountsOnlyInvitedPeople()
    {
        var rows = new List<SheetRow> { Row("invited", "09:01"), Row("invited", ""), Row("invited", "09:05"), Row("walkIn", "09:10") };
        var summary = AttendanceExcel.GetSummary(Meeting(walkIn: false), rows);
        Assert.Equal(new List<string> { "應到人數：3", "實到人數：2", "出席率：67%" }, summary);
    }

    [Fact]
    public void OpenMeeting_HasNoAttendanceRate()
    {
        var rows = new List<SheetRow> { Row("invited", "09:01"), Row("walkIn", "09:10"), Row("guest", "") };
        var summary = AttendanceExcel.GetSummary(Meeting(walkIn: true), rows);
        Assert.Equal(new List<string> { "實到人數：2", "開放非名單人員加入，不計算出席率" }, summary);
    }

    [Fact]
    public void EmptyList_RateIsZero()
    {
        var summary = AttendanceExcel.GetSummary(Meeting(walkIn: false), []);
        Assert.Equal("出席率：0%", summary[2]);
    }
}
