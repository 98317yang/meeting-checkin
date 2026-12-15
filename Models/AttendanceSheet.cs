namespace MeetingCheckin;

public sealed record SheetMeeting(
    string Id, string Name, string SubName,
    string Date, string Start, string End,
    string Location, string[] Hosts, string Host,
    bool AllowWalkIn, int ExpectedCount);

public sealed record SheetRow(
    string UserID, string EmployeeId, string Name, string Department, string Title,
    string ParticipantType, string Source, string? GuestName, string? GuestOrg,
    string In, string Out, string AttendanceStatus,
    string ProxyEmployeeNo, string ProxyDepartment, string ProxyName, string Note);
