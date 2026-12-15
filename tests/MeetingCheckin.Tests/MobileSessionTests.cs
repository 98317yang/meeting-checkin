using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

namespace MeetingCheckin.Tests;

public class MobileSessionTests
{
    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static MobileSessionData? Read(string? header)
    {
        var context = new DefaultHttpContext();
        if (header is not null) context.Request.Headers["X-Meeting-Session"] = header;
        return MobileSession.Read(context.Request, Protection);
    }

    [Fact]
    public void CreatedSession_CanBeReadBack()
    {
        var end = TaipeiTime.Now.AddHours(1);
        var session = MobileSession.Create(Protection, false, "10001", "2026110001", "M-token", end);

        var payload = Read(session);
        Assert.NotNull(payload);
        Assert.False(payload!.IsGuest);
        Assert.Equal("10001", payload.Id);
        Assert.Equal("2026110001", payload.MeetingNo);
        Assert.Equal("M-token", payload.QrToken);
    }

    [Fact]
    public void TamperedOrMissingSession_IsRejected()
    {
        var session = MobileSession.Create(Protection, false, "10001", "2026110001", "M-token", TaipeiTime.Now.AddHours(1));
        Assert.Null(Read(session[..^2] + "xx"));
        Assert.Null(Read(null));
    }

    [Fact]
    public void SessionFromLongEndedMeeting_IsRejected()
    {
        var longAgo = TaipeiTime.Now.AddDays(-30);
        var session = MobileSession.Create(Protection, false, "10001", "2026110001", "M-token", longAgo);
        Assert.Null(Read(session));
    }
}
