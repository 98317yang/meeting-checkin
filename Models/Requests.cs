namespace MeetingCheckin;

public sealed record LoginRequest(string? Account, string? Password);

public sealed record LiffAuthRequest(string? Type, string? QrToken, string? IdToken);

public sealed record LiffBindRequest(string? IdToken, string? Account, string? Password);

public sealed record DevMobileSessionRequest(string? EmpNo, string? QrToken);
public sealed record DevMobileGuestSessionRequest(string? QrToken);

public sealed record GuestProfileRequest(string? Organization, string? Name, string? Title);

// 手機簽到憑證的內容。院內人員的 Id 是員工編號，訪客是 guest_key
public sealed record MobileSessionData(
    bool IsGuest,
    string Id,
    string GuestName,
    string GuestOrg,
    string GuestTitle,
    string MeetingNo,
    string QrToken,
    long ExpiresAt);

public sealed record AttendanceSaveRequest(List<AttendanceRowRequest>? Rows);

public sealed record AttendanceRowRequest(
    string RowKey,
    string? In,
    string? Out,
    string? ProxyEmpNo,
    string? Reason,
    AttendanceOriginal? Original);

// 主持人打開簽到單時的值，存檔前用來確認這一列沒有被別人改過
public sealed record AttendanceOriginal(string? In, string? Out, string? ProxyEmpNo, string? Reason);

// 手機代簽：幫名單上的 EmpNo 簽到或簽退
public sealed record ProxySignRequest(string Action, string EmpNo);

public sealed record MeetingSaveRequest(
    string Name,
    string? Subtitle,
    string Date,
    string Start,
    string End,
    int LocationType,      // 0 無、1 會議室、2 自行輸入
    string? RoomId,
    string? Location,
    string Host1,
    string? Host2,
    string? Host3,
    string? Note,
    List<string>? Participants,   // 受邀人員的員工編號
    bool WalkIn,
    string? Version);      // 編輯時送回開啟頁面時的版本
