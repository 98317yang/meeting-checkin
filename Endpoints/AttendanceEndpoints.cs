namespace MeetingCheckin;

internal static class AttendanceEndpoints
{
    public static void MapAttendanceEndpoints(this WebApplication app)
    {
        app.MapGet("/api/meetings/{meetingNo}/attendance", async (string meetingNo, ClaimsPrincipal principal, IConfiguration configuration) =>
        {
            var sheet = await LoadSheet(meetingNo, RequestHelper.GetEmpNo(principal), configuration);
            if (sheet.Error != null)
                return Results.Json(new { success = false, message = sheet.Error }, statusCode: sheet.StatusCode);
            return Results.Ok(new { success = true, meeting = sheet.Meeting, rows = sheet.Rows });
        });

        // 下載簽到單 Excel
        app.MapGet("/api/meetings/{meetingNo}/attendance/excel", async (string meetingNo, ClaimsPrincipal principal, IConfiguration configuration) =>
        {
            var sheet = await LoadSheet(meetingNo, RequestHelper.GetEmpNo(principal), configuration);
            if (sheet.Error != null)
                return Results.Json(new { success = false, message = sheet.Error }, statusCode: sheet.StatusCode);

            var file = AttendanceExcel.Create(sheet.Meeting!, sheet.Rows);
            return Results.File(file,
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                $"{sheet.Meeting!.Name}_簽到名單.xlsx");
        });

        app.MapPut("/api/meetings/{meetingNo}/attendance", async (
            string meetingNo, ClaimsPrincipal principal, AttendanceSaveRequest request, IConfiguration configuration) =>
        {
            var user = RequestHelper.GetEmpNo(principal);
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
            await connection.OpenAsync();
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);

            try
            {
                const string meetingSql = """
                    SELECT start_time
                    FROM dbo.meeting
                    WHERE meeting_no = @MeetingNo
                      AND deleted = 0
                      AND (@User IN (host1, host2, host3) OR create_user = @User);
                    """;
                DateTime meetingDate;
                await using (var meetingCommand = new SqlCommand(meetingSql, connection, tx))
                {
                    meetingCommand.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                    meetingCommand.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user.Trim();
                    var value = await meetingCommand.ExecuteScalarAsync();
                    if (value is null or DBNull)
                        throw new InvalidOperationException("找不到會議，或您沒有修改簽到名單的權限。");
                    meetingDate = Convert.ToDateTime(value).Date;
                }

                foreach (var row in request.Rows ?? [])
                {
                    // 只有名單上的人可以有簽到紀錄；找不到就代表前端送來的資料與名單不符。
                    var participantId = await ParticipantHelper.FindParticipantId(connection, tx, meetingNo, row.RowKey)
                        ?? throw new InvalidOperationException("此人員不在本次會議名單中，無法修改簽到資料。");

                    DateTime? signIn = ParticipantHelper.ParseAttendanceTime(meetingDate, row.In);
                    DateTime? signOut = ParticipantHelper.ParseAttendanceTime(meetingDate, row.Out);
                    if (signIn.HasValue && signOut.HasValue && signOut < signIn)
                        throw new InvalidOperationException("簽退時間不可早於簽到時間。");

                    // 指定了代簽人卻沒有簽到時間：以前會被當成未簽到而直接刪掉，現在明確擋下。
                    if (!signIn.HasValue && !string.IsNullOrWhiteSpace(row.ProxyEmpNo))
                        throw new InvalidOperationException("已指定代簽人的人員必須填寫簽到時間。");

                    // 先鎖定並讀出資料庫目前的值，再決定要刪除、更新或新增。
                    DateTime? currentIn = null;
                    DateTime? currentOut = null;
                    string currentProxy = "";
                    string currentReason = "";
                    var exists = false;
                    // 簽到時間在 attendance，未出席原因在 participant，兩邊一起鎖定讀出。
                    const string currentSql = """
                        SELECT a.in_time, a.out_time, a.proxy_emp_no, p.reason
                        FROM dbo.participant AS p WITH (UPDLOCK, HOLDLOCK)
                        LEFT JOIN dbo.attendance AS a WITH (UPDLOCK, HOLDLOCK) ON a.participant_id = p.participant_id
                        WHERE p.participant_id = @ParticipantId;
                        """;
                    await using (var current = new SqlCommand(currentSql, connection, tx))
                    {
                        current.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId;
                        await using var reader = await current.ExecuteReaderAsync();
                        if (await reader.ReadAsync())
                        {
                            exists = reader["in_time"] is not DBNull;
                            currentIn = exists ? Convert.ToDateTime(reader["in_time"]) : null;
                            currentOut = reader["out_time"] is DBNull ? null : Convert.ToDateTime(reader["out_time"]);
                            currentProxy = reader["proxy_emp_no"] is DBNull ? "" : reader["proxy_emp_no"].ToString()?.Trim() ?? "";
                            currentReason = reader["reason"] is DBNull ? "" : reader["reason"].ToString()?.Trim() ?? "";
                        }
                    }

                    // 樂觀並行控制：前端送回主持人開啟簽到單時看到的值。若資料庫已經不同
                    // （例如本人剛用手機簽到或簽退），代表畫面上的資料過期，整批存檔取消，
                    // 避免用舊資料蓋掉新的紀錄。
                    if (row.Original is null)
                        throw new InvalidOperationException("簽到單版本過舊，請重新整理頁面後再儲存。");
                    static string Minute(DateTime? value) => value?.ToString("HH:mm") ?? "";
                    static bool Same(string? a, string? b) => (a ?? "").Trim() == (b ?? "").Trim();
                    if (!Same(Minute(currentIn), row.Original.In) || !Same(Minute(currentOut), row.Original.Out)
                        || !Same(currentProxy, row.Original.ProxyEmpNo) || !Same(currentReason, row.Original.Reason))
                        throw new InvalidOperationException("有人員的簽到資料在您開啟簽到單後被更新（例如本人剛用手機簽到或簽退），本次未儲存。請重新整理簽到單後再修改。");

                    // 未出席：刪除簽到紀錄（修改歷程會留下這次刪除），並記錄未出席原因。
                    if (!signIn.HasValue)
                    {
                        await using var absent = new SqlCommand("""
                            DELETE FROM dbo.attendance WHERE participant_id = @ParticipantId;
                            UPDATE dbo.participant SET reason = @Reason WHERE participant_id = @ParticipantId;
                            """, connection, tx);
                        absent.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId;
                        absent.Parameters.Add("@Reason", SqlDbType.NVarChar, 500).Value = Db.DbValue(row.Reason);
                        await absent.ExecuteNonQueryAsync();
                        if (exists)
                            await Db.AddLog(connection, tx, participantId, "D", currentIn, currentOut, currentProxy, user, "sheet");
                        continue;
                    }

                    // 主持人改了時間，代簽人就記成主持人
                    var timeChanged = !exists || Minute(currentIn) != Minute(signIn) || Minute(currentOut) != Minute(signOut);
                    var effectiveProxy = timeChanged
                        ? user.Trim()
                        : (!string.IsNullOrWhiteSpace(row.ProxyEmpNo) ? row.ProxyEmpNo.Trim() : currentProxy);

                    const string upsertSql = """
                        IF EXISTS (SELECT 1 FROM dbo.attendance WHERE participant_id = @ParticipantId)
                            UPDATE dbo.attendance
                            SET in_time = @InTime,
                                out_time = @OutTime,
                                proxy_emp_no = @ProxyEmpNo,
                                update_user = @User,
                                update_time = GETDATE()
                            WHERE participant_id = @ParticipantId;
                        ELSE
                            INSERT dbo.attendance
                                (participant_id, in_time, out_time, proxy_emp_no, update_user, update_time)
                            VALUES
                                (@ParticipantId, @InTime, @OutTime, @ProxyEmpNo, @User, GETDATE());

                        -- 已出席就沒有未出席原因。
                        UPDATE dbo.participant SET reason = NULL WHERE participant_id = @ParticipantId;
                        """;
                    await using var upsert = new SqlCommand(upsertSql, connection, tx);
                    upsert.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId;
                    upsert.Parameters.Add("@InTime", SqlDbType.DateTime2).Value = signIn.Value;
                    upsert.Parameters.Add("@OutTime", SqlDbType.DateTime2).Value = (object?)signOut ?? DBNull.Value;
                    upsert.Parameters.Add("@ProxyEmpNo", SqlDbType.VarChar, 20).Value = Db.DbValue(effectiveProxy);
                    upsert.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user.Trim();
                    await upsert.ExecuteNonQueryAsync();

                    if (timeChanged || effectiveProxy != currentProxy)
                        await Db.AddLog(connection, tx, participantId, exists ? "U" : "I", signIn, signOut, effectiveProxy, user, "sheet");
                }

                await tx.CommitAsync();
                return Results.Ok(new { success = true });
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                return Results.Json(new { success = false, message = Db.GetErrorMessage(ex) }, statusCode: 400);
            }
        });

        // 手機：讀自己的簽到狀態
        app.MapGet("/api/meetings/{meetingNo}/my-attendance", async (
            string meetingNo, HttpRequest httpRequest, IDataProtectionProvider dataProtectionProvider, IConfiguration configuration) =>
        {
            var (session, problem) = await MobileSession.ReadForMeetingAsync(httpRequest, dataProtectionProvider, configuration, meetingNo);
            if (problem != null) return problem;

            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
            await connection.OpenAsync();
            const string sql = """
                SELECT a.in_time, a.out_time, a.proxy_emp_no,
                       ISNULL(u.CNM, a.proxy_emp_no) AS proxy_name,
                       ISNULL(u.DPCNM, N'') AS proxy_department
                FROM dbo.participant p
                JOIN dbo.attendance a ON a.participant_id = p.participant_id
                LEFT JOIN LineDB.dbo.UserInfo u ON u.SNTOPID = a.proxy_emp_no
                WHERE p.meeting_no = @MeetingNo
                  AND ((@IsGuest = 0 AND p.emp_no = @Id) OR (@IsGuest = 1 AND p.guest_key = @Id));
                """;
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
            command.Parameters.Add("@IsGuest", SqlDbType.Bit).Value = session!.IsGuest;
            command.Parameters.Add("@Id", SqlDbType.VarChar, 20).Value = session.Id;
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return Results.Ok(new { @in = "", @out = "", proxyEmpNo = "", proxyName = "", proxyDepartment = "" });
            var hasProxy = reader["proxy_emp_no"] is not DBNull;
            return Results.Ok(new
            {
                @in = ParticipantHelper.FormatTime(reader["in_time"]),
                @out = ParticipantHelper.FormatTime(reader["out_time"]),
                proxyEmpNo = hasProxy ? reader["proxy_emp_no"].ToString() : "",
                proxyName = hasProxy ? reader["proxy_name"].ToString() : "",
                proxyDepartment = hasProxy ? reader["proxy_department"].ToString() : ""
            });
        }).AllowAnonymous();

        // 手機：本人簽到、簽退（action 是 signin 或 signout）
        app.MapPost("/api/meetings/{meetingNo}/attendance/{action}", async (
            string meetingNo, string action, HttpRequest httpRequest, IDataProtectionProvider dataProtectionProvider, IConfiguration configuration) =>
        {
            if (action is not ("signin" or "signout"))
                return Results.BadRequest(new { success = false, message = "簽到動作不正確。" });

            var (session, problem) = await MobileSession.ReadForMeetingAsync(httpRequest, dataProtectionProvider, configuration, meetingNo);
            if (problem != null) return problem;

            if (session!.IsGuest && (session.GuestName == "" || session.GuestOrg == "" || session.GuestTitle == ""))
                return Results.BadRequest(new { success = false, message = "請先填寫單位、姓名和職稱再簽到。" });

            // 訪客自己簽到時沒有員工編號，update_user 存 NULL
            return await SaveSingleAttendance(meetingNo, action, session.IsGuest, session.Id,
                proxyEmpNo: null, user: session.IsGuest ? null : session.Id, configuration);
        }).AllowAnonymous();

        // 手機：幫名單上的同事代簽
        app.MapPost("/api/meetings/{meetingNo}/attendance/proxy", async (
            string meetingNo, ProxySignRequest request, HttpRequest httpRequest, IDataProtectionProvider dataProtectionProvider, IConfiguration configuration) =>
        {
            if (request.Action is not ("signin" or "signout"))
                return Results.BadRequest(new { success = false, message = "代簽動作不正確。" });

            var (session, problem) = await MobileSession.ReadForMeetingAsync(httpRequest, dataProtectionProvider, configuration, meetingNo);
            if (problem != null) return problem;
            if (session!.IsGuest)
                return Results.BadRequest(new { success = false, message = "訪客不能使用代簽。" });

            return await SaveSingleAttendance(meetingNo, request.Action, false, request.EmpNo,
                proxyEmpNo: session.Id, user: session.Id, configuration);
        }).AllowAnonymous();
    }

    internal record SheetResult(SheetMeeting? Meeting, List<SheetRow> Rows, string? Error = null, int StatusCode = 200);

    // 讀出簽到單（會議資料＋名單），只有主持人或建立者可以看
    internal static async Task<SheetResult> LoadSheet(string meetingNo, string empNo, IConfiguration configuration)
    {
        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
        await connection.OpenAsync();

        SheetMeeting meeting;
        const string meetingSql = """
            SELECT m.meeting_no, m.name, m.subtitle, m.start_time, m.end_time,
                   m.location_type, m.room_id, m.location, r.room_name, m.walk_in, m.expected_count,
                   m.host1, m.host2, m.host3, m.create_user,
                   u1.CNM AS host1_name, u2.CNM AS host2_name, u3.CNM AS host3_name
            FROM dbo.meeting m
            LEFT JOIN dbo.room r ON r.room_id = m.room_id
            LEFT JOIN LineDB.dbo.UserInfo u1 ON u1.SNTOPID = m.host1
            LEFT JOIN LineDB.dbo.UserInfo u2 ON u2.SNTOPID = m.host2
            LEFT JOIN LineDB.dbo.UserInfo u3 ON u3.SNTOPID = m.host3
            WHERE m.meeting_no = @MeetingNo AND m.deleted = 0;
            """;
        await using (var command = new SqlCommand(meetingSql, connection))
        {
            command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return new SheetResult(null, [], "找不到會議。", 404);
            string Text(string column) => reader[column] is DBNull ? "" : reader[column].ToString()!.Trim();

            var hosts = new[] { Text("host1"), Text("host2"), Text("host3") };
            if (!hosts.Contains(empNo) && Text("create_user") != empNo)
                return new SheetResult(null, [], "只有主持人可以查看簽到名單。", 403);

            var start = Convert.ToDateTime(reader["start_time"]);
            var end = Convert.ToDateTime(reader["end_time"]);
            var hostNames = new[] { ("host1", "host1_name"), ("host2", "host2_name"), ("host3", "host3_name") }
                .Where(x => Text(x.Item1) != "")
                .Select(x => Text(x.Item2) != "" ? Text(x.Item2) : Text(x.Item1))
                .ToArray();
            var location = Convert.ToInt32(reader["location_type"]) switch
            {
                1 => Text("room_name") != "" ? Text("room_name") : Text("room_id"),
                2 => Text("location"),
                _ => "無"
            };
            meeting = new SheetMeeting(
                MeetingNo: Text("meeting_no"),
                Name: Text("name"),
                Subtitle: Text("subtitle"),
                Date: start.ToString("yyyy-MM-dd"),
                Start: start.ToString("HH:mm"),
                End: end.ToString("HH:mm"),
                Location: location,
                Hosts: hostNames,
                WalkIn: Convert.ToBoolean(reader["walk_in"]),
                ExpectedCount: Convert.ToInt32(reader["expected_count"]));
        }

        var rows = new List<SheetRow>();
        const string sql = """
            SELECT p.participant_id, p.source, p.emp_no, p.reason,
                   ISNULL(u.CNM, p.guest_name) AS name,
                   ISNULL(u.DPCNM, p.guest_org) AS department,
                   ISNULL(u.DUTNM, ISNULL(p.guest_title, N'')) AS title,
                   a.in_time, a.out_time, a.proxy_emp_no,
                   ISNULL(proxy.CNM, a.proxy_emp_no) AS proxy_name,
                   ISNULL(proxy.DPCNM, N'') AS proxy_department
            FROM dbo.participant p
            LEFT JOIN LineDB.dbo.UserInfo u ON u.SNTOPID = p.emp_no
            LEFT JOIN dbo.attendance a ON a.participant_id = p.participant_id
            LEFT JOIN LineDB.dbo.UserInfo proxy ON proxy.SNTOPID = a.proxy_emp_no
            WHERE p.meeting_no = @MeetingNo
            ORDER BY p.source, name;
            """;
        await using var listCommand = new SqlCommand(sql, connection);
        listCommand.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
        await using var listReader = await listCommand.ExecuteReaderAsync();
        while (await listReader.ReadAsync())
        {
            string Text(string column) => listReader[column] is DBNull ? "" : listReader[column].ToString()!.Trim();
            var source = Convert.ToInt32(listReader["source"]);
            var signedIn = listReader["in_time"] is not DBNull;
            rows.Add(new SheetRow(
                RowKey: ParticipantHelper.GetRowKey(source, listReader["emp_no"], Convert.ToInt32(listReader["participant_id"])),
                EmpNo: Text("emp_no"),
                Name: Text("name"),
                Department: Text("department"),
                Title: Text("title"),
                Source: ParticipantHelper.SourceName(source),
                In: ParticipantHelper.FormatTime(listReader["in_time"]),
                Out: ParticipantHelper.FormatTime(listReader["out_time"]),
                Status: signedIn ? "出席" : "未出席",
                ProxyEmpNo: Text("proxy_emp_no"),
                ProxyDepartment: Text("proxy_department"),
                ProxyName: Text("proxy_name"),
                Reason: Text("reason")));
        }

        return new SheetResult(meeting, rows);
    }

    // 手機簽到、簽退、代簽共用
    // id：院內人員是員工編號，訪客是 guest_key；user：操作的人，訪客自己操作時是 null
    internal static async Task<IResult> SaveSingleAttendance(string meetingNo, string action, bool isGuest, string? id,
        string? proxyEmpNo, string? user, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(id))
            return Results.BadRequest(new { success = false, message = "缺少簽到人員資料。" });
        id = id.Trim();
        var isProxy = proxyEmpNo != null;
        var via = isProxy ? "proxy" : "mobile";
        var now = TaipeiTime.Now;

        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
        await connection.OpenAsync();
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);

        try
        {
            DateTime start, end;
            string[] hosts;
            bool walkIn;
            await using (var meetingCommand = new SqlCommand("""
                SELECT start_time, end_time, host1, host2, host3, create_user, walk_in
                FROM dbo.meeting
                WHERE meeting_no = @MeetingNo AND deleted = 0;
                """, connection, tx))
            {
                meetingCommand.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                await using var reader = await meetingCommand.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) throw new InvalidOperationException("找不到會議。");
                start = Convert.ToDateTime(reader["start_time"]);
                end = Convert.ToDateTime(reader["end_time"]);
                hosts = new[] { "host1", "host2", "host3", "create_user" }
                    .Select(column => reader[column] is DBNull ? "" : reader[column].ToString()!.Trim())
                    .ToArray();
                walkIn = Convert.ToBoolean(reader["walk_in"]);
            }

            if (SignInRule.CheckTime(action, start, end, now) is { } timeProblem)
                throw new InvalidOperationException(timeProblem);

            // 代簽：開放式會議不能代簽；代簽的人要是主持人或名單上的院內人員
            if (isProxy)
            {
                if (walkIn)
                    throw new InvalidOperationException("這場會議開放非名單人員加入，不能代簽。");
                await using var check = new SqlCommand(
                    "SELECT COUNT(*) FROM dbo.participant WHERE meeting_no = @MeetingNo AND emp_no = @EmpNo;", connection, tx);
                check.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                check.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = proxyEmpNo;
                var isParticipant = Convert.ToInt32(await check.ExecuteScalarAsync()) > 0;
                if (!isParticipant && !hosts.Contains(proxyEmpNo))
                    throw new InvalidOperationException("只有這場會議的院內參加者可以代簽。");
            }

            // 找出這個人在名單上的那一列。UPDLOCK、HOLDLOCK：同一個人連按兩次時，第二次會等第一次做完
            int? participantId;
            await using (var find = new SqlCommand("""
                SELECT participant_id
                FROM dbo.participant WITH (UPDLOCK, HOLDLOCK)
                WHERE meeting_no = @MeetingNo
                  AND ((@IsGuest = 0 AND emp_no = @Id) OR (@IsGuest = 1 AND guest_key = @Id));
                """, connection, tx))
            {
                find.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                find.Parameters.Add("@IsGuest", SqlDbType.Bit).Value = isGuest;
                find.Parameters.Add("@Id", SqlDbType.VarChar, 20).Value = id;
                var value = await find.ExecuteScalarAsync();
                participantId = value is null or DBNull ? null : Convert.ToInt32(value);
            }

            if (participantId is null)
            {
                if (isGuest)
                    throw new InvalidOperationException("請先填寫訪客資料再簽到。");
                // 開放式會議：院內人員自己第一次簽到時加進名單，算現場加入（source = 2）
                if (!(walkIn && !isProxy && action == "signin"))
                    throw new InvalidOperationException("這個人不在會議名單上，不能簽到。");

                await using var add = new SqlCommand("""
                    INSERT dbo.participant (meeting_no, source, emp_no, create_user)
                    OUTPUT INSERTED.participant_id
                    VALUES (@MeetingNo, 2, @EmpNo, @EmpNo);
                    """, connection, tx);
                add.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                add.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = id;
                participantId = Convert.ToInt32(await add.ExecuteScalarAsync());
            }

            DateTime? oldIn = null;
            DateTime? oldOut = null;
            var oldProxy = "";
            await using (var current = new SqlCommand("""
                SELECT in_time, out_time, proxy_emp_no
                FROM dbo.attendance WITH (UPDLOCK, HOLDLOCK)
                WHERE participant_id = @ParticipantId;
                """, connection, tx))
            {
                current.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId.Value;
                await using var reader = await current.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    oldIn = Convert.ToDateTime(reader["in_time"]);
                    oldOut = reader["out_time"] is DBNull ? null : Convert.ToDateTime(reader["out_time"]);
                    oldProxy = reader["proxy_emp_no"] is DBNull ? "" : reader["proxy_emp_no"].ToString()!.Trim();
                }
            }

            if (!isProxy && oldProxy != "")
                throw new InvalidOperationException($"這筆是員工 {oldProxy} 代簽的，請由代簽的人簽退；要更正請主持人在簽到單修改。");

            if (action == "signin")
            {
                if (oldIn.HasValue)
                    throw new InvalidOperationException("已經簽到過了，請重新整理。");

                await using var insert = new SqlCommand("""
                    INSERT dbo.attendance (participant_id, in_time, proxy_emp_no, update_user, update_time)
                    VALUES (@ParticipantId, @Now, @ProxyEmpNo, @User, @Now);

                    -- 人到了，未出席原因就清掉
                    UPDATE dbo.participant SET reason = NULL WHERE participant_id = @ParticipantId;
                    """, connection, tx);
                insert.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId.Value;
                insert.Parameters.Add("@ProxyEmpNo", SqlDbType.VarChar, 20).Value = (object?)proxyEmpNo ?? DBNull.Value;
                insert.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = (object?)user ?? DBNull.Value;
                insert.Parameters.Add("@Now", SqlDbType.DateTime2).Value = now;
                await insert.ExecuteNonQueryAsync();
                await Db.AddLog(connection, tx, participantId.Value, "I", now, null, proxyEmpNo, user, via);
            }
            else
            {
                if (!oldIn.HasValue)
                    throw new InvalidOperationException("還沒簽到，不能簽退。");
                if (oldOut.HasValue)
                    throw new InvalidOperationException("已經簽退過了，請重新整理。");
                if (isProxy && oldProxy != proxyEmpNo)
                    throw new InvalidOperationException("這個人不是您代簽的，只有原本代簽的人可以幫他簽退。");

                await using var update = new SqlCommand("""
                    UPDATE dbo.attendance
                    SET out_time = @Now, update_user = @User, update_time = @Now
                    WHERE participant_id = @ParticipantId AND out_time IS NULL;
                    """, connection, tx);
                update.Parameters.Add("@ParticipantId", SqlDbType.Int).Value = participantId.Value;
                update.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = (object?)user ?? DBNull.Value;
                update.Parameters.Add("@Now", SqlDbType.DateTime2).Value = now;
                if (await update.ExecuteNonQueryAsync() != 1)
                    throw new InvalidOperationException("簽退狀態已經被更新，請重新整理。");
                await Db.AddLog(connection, tx, participantId.Value, "U", oldIn, now, oldProxy == "" ? null : oldProxy, user, via);
            }

            await tx.CommitAsync();
            return Results.Ok(new { success = true });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return Results.Json(new { success = false, message = Db.GetErrorMessage(ex) }, statusCode: 400);
        }
    }
}
