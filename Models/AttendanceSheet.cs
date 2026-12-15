namespace MeetingCheckin;

public sealed record SheetMeeting(
    string MeetingNo, string Name, string Subtitle,
    string Date, string Start, string End,
    string Location, string[] Hosts,
    bool WalkIn, int ExpectedCount);

public sealed record SheetRow(
    string RowKey, string EmpNo, string Name, string Department, string Title,
    string Source, string In, string Out, string Status,
    string ProxyEmpNo, string ProxyDepartment, string ProxyName, string Reason);
