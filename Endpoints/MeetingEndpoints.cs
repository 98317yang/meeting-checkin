namespace MeetingCheckin;

internal static class MeetingEndpoints
{
    public static void MapMeetingEndpoints(this WebApplication app)
    {
        app.MapPost("/api/meetings", async (MeetingSaveRequest request, ClaimsPrincipal principal, IConfiguration configuration) =>
            await SaveMeeting(request, RequestHelper.GetEmpNo(principal), null, configuration));

        app.MapPut("/api/meetings/{meetingNo}", async (string meetingNo, MeetingSaveRequest request, ClaimsPrincipal principal, IConfiguration configuration) =>
            await SaveMeeting(request, RequestHelper.GetEmpNo(principal), meetingNo, configuration));

        app.MapGet("/api/meetings", async (
            ClaimsPrincipal principal,
            string? keyword,
            DateTime? startDate,
            DateTime? endDate,
            IConfiguration configuration) =>
        {
            var user = RequestHelper.GetEmpNo(principal);
            var list = new List<object>();
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
            await connection.OpenAsync();

            var sql = MeetingSelect + """
                WHERE m.deleted = 0
                  AND @User IN (m.host1, m.host2, m.host3, m.create_user)
                  AND (@Keyword IS NULL OR m.name LIKE N'%' + @Keyword + N'%' OR m.meeting_no LIKE '%' + @Keyword + '%')
                  AND (@StartDate IS NULL OR m.start_time >= @StartDate)
                  AND (@EndDate IS NULL OR m.start_time < DATEADD(DAY, 1, @EndDate))
                ORDER BY m.start_time DESC;
                """;

            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user.Trim();
            command.Parameters.Add("@Keyword", SqlDbType.NVarChar, 100).Value = Db.DbValue(keyword);
            command.Parameters.Add("@StartDate", SqlDbType.DateTime2).Value = (object?)startDate ?? DBNull.Value;
            command.Parameters.Add("@EndDate", SqlDbType.DateTime2).Value = (object?)endDate ?? DBNull.Value;

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                list.Add(ReadMeeting(reader));

            return Results.Ok(list);
        });

        // 手機：用 QR Code 取得會議和名單
        app.MapGet("/api/meetings/by-token/{qrToken}", async (
            string qrToken, HttpRequest httpRequest, IDataProtectionProvider provider, IConfiguration configuration) =>
        {
            var session = MobileSession.Read(httpRequest, provider);
            if (session == null || session.QrToken != qrToken.Trim())
                return MobileSession.SessionExpired();
            if (await MobileSession.CheckAsync(session, configuration) is { } problem)
                return problem;
            return await GetMeetingDetail(session.MeetingNo, session.IsGuest ? "" : session.Id, configuration);
        }).AllowAnonymous();

        app.MapGet("/api/meetings/{meetingNo}", async (string meetingNo, ClaimsPrincipal principal, IConfiguration configuration) =>
            await GetMeetingDetail(meetingNo, RequestHelper.GetEmpNo(principal), configuration));

        app.MapDelete("/api/meetings/{meetingNo}", async (string meetingNo, ClaimsPrincipal principal, IConfiguration configuration) =>
        {
            var user = RequestHelper.GetEmpNo(principal);
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
            await connection.OpenAsync();

            // 只有建立者能刪除，而且已有人簽到的會議不能刪除，避免簽到紀錄跟著從畫面上消失。
            // 刪除是把 deleted 設成 1，資料仍保留在資料庫。
            const string checkSql = """
                SELECT m.create_user,
                       CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.participant hp JOIN dbo.attendance ha ON ha.participant_id = hp.participant_id WHERE hp.meeting_no = m.meeting_no) THEN 1 ELSE 0 END AS BIT) AS HasAttendance
                FROM dbo.meeting AS m
                WHERE m.meeting_no = @MeetingNo AND m.deleted = 0;
                """;
            await using (var check = new SqlCommand(checkSql, connection))
            {
                check.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                await using var reader = await check.ExecuteReaderAsync();
                if (!await reader.ReadAsync())
                    return Results.NotFound(new { success = false, message = "找不到會議。" });
                if (!string.Equals(reader["create_user"].ToString()?.Trim(), user, StringComparison.OrdinalIgnoreCase))
                    return Results.Json(new { success = false, message = "只有會議建立者可以刪除會議。" }, statusCode: 403);
                if (Convert.ToBoolean(reader["HasAttendance"]))
                    return Results.BadRequest(new { success = false, message = "已有人簽到的會議不能刪除。" });
            }

            // 條件再寫一次在 UPDATE 裡：檢查與刪除之間若剛好有人簽到，就不會刪到。
            const string sql = """
                UPDATE m
                SET deleted = 1,
                    delete_time = GETDATE(),
                    delete_user = @User,
                    update_user = @User,
                    update_time = GETDATE()
                FROM dbo.meeting AS m
                WHERE m.meeting_no = @MeetingNo
                  AND m.deleted = 0
                  AND m.create_user = @User
                  AND NOT EXISTS (SELECT 1 FROM dbo.participant hp
                                  JOIN dbo.attendance ha ON ha.participant_id = hp.participant_id
                                  WHERE hp.meeting_no = m.meeting_no);
                """;
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
            command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user;
            if (await command.ExecuteNonQueryAsync() == 0)
                return Results.BadRequest(new { success = false, message = "會議剛剛有人簽到，無法刪除。請重新整理。" });
            return Results.Ok(new { success = true });
        });
    }

    internal static async Task<IResult> SaveMeeting(MeetingSaveRequest request, string user, string? existingMeetingNo, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Host1))
            return Results.BadRequest(new { success = false, message = "會議名稱和主持人 1 不可空白。" });

        DateTime start;
        DateTime end;
        try
        {
            start = ParticipantHelper.CombineDateTime(request.Date, request.Start);
            end = ParticipantHelper.CombineDateTime(request.Date, request.End);
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { success = false, message = ex.Message });
        }

        if (end <= start)
            return Results.BadRequest(new { success = false, message = "會議結束時間必須晚於開始時間。" });

        var hosts = new[] { request.Host1, request.Host2, request.Host3 }
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!.Trim())
            .ToList();

        if (hosts.Distinct(StringComparer.OrdinalIgnoreCase).Count() != hosts.Count)
            return Results.BadRequest(new { success = false, message = "主持人不可重複。" });

        // 受邀名單，主持人也一定在名單裡
        var invited = (request.Participants ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Concat(hosts)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (request.LocationType == 1 && string.IsNullOrWhiteSpace(request.RoomId))
            return Results.BadRequest(new { success = false, message = "請選擇院內會議室。" });
        if (request.LocationType == 2 && string.IsNullOrWhiteSpace(request.Location))
            return Results.BadRequest(new { success = false, message = "請輸入自訂會議地點。" });

        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
        await connection.OpenAsync();
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);

        try
        {
            var meetingNo = existingMeetingNo?.Trim();
            var isNew = string.IsNullOrWhiteSpace(meetingNo);
            var meetingEnded = false;

            if (isNew)
            {
                var prefix = start.ToString("yyyyMM");
                const string noSql = """
                    SELECT @Prefix + RIGHT('0000' + CONVERT(VARCHAR(4),
                        ISNULL(MAX(TRY_CONVERT(INT, RIGHT(meeting_no, 4))), 0) + 1), 4)
                    FROM dbo.meeting WITH (UPDLOCK, HOLDLOCK)
                    WHERE meeting_no LIKE @Prefix + '%';
                    """;
                await using var noCommand = new SqlCommand(noSql, connection, tx);
                noCommand.Parameters.Add("@Prefix", SqlDbType.VarChar, 6).Value = prefix;
                meetingNo = Convert.ToString(await noCommand.ExecuteScalarAsync())!;
            }
            else
            {
                // 讀出目前的會議狀態並鎖定，用來判斷版本與修改限制。
                const string checkSql = """
                    SELECT m.version, m.start_time, m.end_time, m.walk_in,
                           m.host1, m.host2, m.host3,
                           CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.participant hp JOIN dbo.attendance ha ON ha.participant_id = hp.participant_id WHERE hp.meeting_no = m.meeting_no) THEN 1 ELSE 0 END AS BIT) AS HasAttendance
                    FROM dbo.meeting AS m WITH (UPDLOCK, HOLDLOCK)
                    WHERE m.meeting_no = @MeetingNo
                      AND m.deleted = 0
                      AND @User IN (m.create_user, m.host1, m.host2, m.host3);
                    """;
                await using var check = new SqlCommand(checkSql, connection, tx);
                check.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo!;
                check.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user;
                await using (var current = await check.ExecuteReaderAsync())
                {
                    if (!await current.ReadAsync())
                        throw new InvalidOperationException("找不到會議，或您沒有修改權限。");

                    // 樂觀並行控制：編輯頁送回開啟時的版本。不同代表這段期間有人存過，避免互相覆蓋。
                    if (MeetingRule.CheckVersion(request.Version, Convert.ToBase64String((byte[])current["version"])) is { } versionProblem)
                        throw new InvalidOperationException(versionProblem);

                    static string? Slot(object value) => value is DBNull ? null : value.ToString();
                    var originalEnd = Convert.ToDateTime(current["end_time"]);
                    var fieldProblem = MeetingRule.CheckMeetingFields(
                        hasAttendance: Convert.ToBoolean(current["HasAttendance"]),
                        originalStart: Convert.ToDateTime(current["start_time"]),
                        originalEnd: originalEnd,
                        originalHosts: [Slot(current["host1"]), Slot(current["host2"]), Slot(current["host3"])],
                        originalWalkIn: Convert.ToBoolean(current["walk_in"]),
                        newStart: start,
                        newHosts: [request.Host1, request.Host2, request.Host3],
                        newWalkIn: request.WalkIn,
                        now: TaipeiTime.Now);
                    if (fieldProblem is not null)
                        throw new InvalidOperationException(fieldProblem);
                    meetingEnded = MeetingRule.HasEnded(originalEnd, TaipeiTime.Now);
                }
            }

            if (isNew)
            {
                const string insertSql = """
                    INSERT dbo.meeting
                    (
                        meeting_no, name, subtitle, start_time, end_time,
                        location_type, room_id, location,
                        host1, host2, host3,
                        qr_token, create_user, create_time,
                        update_user, update_time, note,
                        walk_in, expected_count
                    )
                    VALUES
                    (
                        @MeetingNo, @Name, @Subtitle, @Start, @End,
                        @LocationType, @RoomId, @Location,
                        @Host1, @Host2, @Host3,
                        @QrToken, @User, GETDATE(),
                        NULL, NULL, @Note,
                        @WalkIn, @ExpectedCount
                    );
                    """;
                var qrToken = await QrToken.NewUniqueTokenAsync(connection, tx, meetingNo!);
                await using var command = new SqlCommand(insertSql, connection, tx);
                AddMeetingParameters(command, meetingNo!, request, user, start, end, invited.Count, qrToken);
                await command.ExecuteNonQueryAsync();
            }
            else
            {
                const string updateSql = """
                    UPDATE dbo.meeting
                    SET name = @Name,
                        subtitle = @Subtitle,
                        start_time = @Start,
                        end_time = @End,
                        location_type = @LocationType,
                        room_id = @RoomId,
                        location = @Location,
                        host1 = @Host1,
                        host2 = @Host2,
                        host3 = @Host3,
                        note = @Note,
                        walk_in = @WalkIn,
                        expected_count = @ExpectedCount,
                        update_user = @User,
                        update_time = GETDATE()
                    WHERE meeting_no = @MeetingNo;
                    """;
                await using var command = new SqlCommand(updateSql, connection, tx);
                AddMeetingParameters(command, meetingNo!, request, user, start, end, invited.Count, "");
                if (await command.ExecuteNonQueryAsync() == 0)
                    throw new InvalidOperationException("會議無法修改，請確認權限或會議是否存在。");
            }

            // 同步受邀名單（Source = 1）。現場加入者（Source = 2）與訪客（Source = 3）不在此頁維護。
            var existingInvited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var existingWalkIns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            const string existingSql = """
                SELECT emp_no, source
                FROM dbo.participant WITH (UPDLOCK, HOLDLOCK)
                WHERE meeting_no = @MeetingNo AND emp_no IS NOT NULL;
                """;
            await using (var existingCommand = new SqlCommand(existingSql, connection, tx))
            {
                existingCommand.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo!;
                await using var reader = await existingCommand.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var empNo = reader["emp_no"].ToString()?.Trim() ?? "";
                    if (Convert.ToInt32(reader["source"]) == 1) existingInvited.Add(empNo);
                    else existingWalkIns.Add(empNo);
                }
            }

            var submittedInvited = invited.ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (MeetingRule.CheckInvitedList(meetingEnded, existingInvited, submittedInvited) is { } listProblem)
                throw new InvalidOperationException(listProblem);
            var removedInvited = existingInvited.Where(x => !submittedInvited.Contains(x)).ToList();

            // 已經簽到的人不可從名單移除，避免修改會議時連帶刪掉簽到紀錄。
            // 資料庫的外來鍵也會擋下這種刪除，這裡先檢查是為了給出看得懂的訊息。
            if (removedInvited.Count > 0)
            {
                var signedRemoved = new List<string>();
                const string signedSql = """
                    SELECT p.emp_no, ISNULL(NULLIF(LTRIM(RTRIM(u.CNM)), N''), p.emp_no) AS DisplayName
                    FROM dbo.participant AS p
                    JOIN dbo.attendance AS a ON a.participant_id = p.participant_id
                    LEFT JOIN LineDB.dbo.UserInfo AS u ON u.SNTOPID = p.emp_no
                    WHERE p.meeting_no = @MeetingNo
                      AND p.emp_no IS NOT NULL;
                    """;
                await using (var signedCommand = new SqlCommand(signedSql, connection, tx))
                {
                    signedCommand.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo!;
                    await using var signedReader = await signedCommand.ExecuteReaderAsync();
                    var removedSet = removedInvited.ToHashSet(StringComparer.OrdinalIgnoreCase);
                    while (await signedReader.ReadAsync())
                    {
                        var empNo = signedReader["emp_no"]?.ToString()?.Trim() ?? "";
                        if (removedSet.Contains(empNo))
                            signedRemoved.Add($"{signedReader["DisplayName"]}（{empNo}）");
                    }
                }

                if (signedRemoved.Count > 0)
                    throw new InvalidOperationException(
                        $"以下人員已有簽到紀錄，無法從參與名單移除：{string.Join("、", signedRemoved)}。如需更正，請至簽到名單調整。");
            }

            foreach (var removed in removedInvited)
            {
                await using var deleteParticipant = new SqlCommand(
                    "DELETE FROM dbo.participant WHERE meeting_no=@MeetingNo AND emp_no=@EmpNo AND source=1;",
                    connection, tx);
                deleteParticipant.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo!;
                deleteParticipant.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = removed;
                await deleteParticipant.ExecuteNonQueryAsync();
            }

            foreach (var empNo in submittedInvited)
            {
                string sql;
                if (existingInvited.Contains(empNo))
                    sql = """
                        UPDATE dbo.participant
                        SET update_user=@User, update_time=GETDATE()
                        WHERE meeting_no=@MeetingNo AND emp_no=@EmpNo;
                        """;
                else if (existingWalkIns.Contains(empNo))
                    // 原本是現場加入的人，主持人這次把他正式加進名單：升級為受邀者，保留原本的簽到紀錄。
                    sql = """
                        UPDATE dbo.participant
                        SET source=1, update_user=@User, update_time=GETDATE()
                        WHERE meeting_no=@MeetingNo AND emp_no=@EmpNo;
                        """;
                else
                    sql = """
                        INSERT dbo.participant
                            (meeting_no, source, emp_no, create_user)
                        VALUES (@MeetingNo, 1, @EmpNo, @User);
                        """;
                await using var command = new SqlCommand(sql, connection, tx);
                command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo!;
                command.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = empNo;
                command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user;
                await command.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return Results.Ok(new { success = true, meetingNo });
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            return Results.Json(new { success = false, message = Db.GetErrorMessage(ex) }, statusCode: 400);
        }
    }

    private static void AddMeetingParameters(SqlCommand command, string meetingNo, MeetingSaveRequest request, string user,
        DateTime start, DateTime end, int invitedCount, string qrToken)
    {
        command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo;
        command.Parameters.Add("@Name", SqlDbType.NVarChar, 100).Value = request.Name.Trim();
        command.Parameters.Add("@Subtitle", SqlDbType.NVarChar, 100).Value = Db.DbValue(request.Subtitle);
        command.Parameters.Add("@Start", SqlDbType.DateTime2).Value = start;
        command.Parameters.Add("@End", SqlDbType.DateTime2).Value = end;
        command.Parameters.Add("@LocationType", SqlDbType.TinyInt).Value = request.LocationType;
        command.Parameters.Add("@RoomId", SqlDbType.NVarChar, 20).Value = request.LocationType == 1 ? Db.DbValue(request.RoomId) : DBNull.Value;
        command.Parameters.Add("@Location", SqlDbType.NVarChar, 200).Value = request.LocationType == 2 ? Db.DbValue(request.Location) : DBNull.Value;
        command.Parameters.Add("@Host1", SqlDbType.VarChar, 20).Value = request.Host1.Trim();
        command.Parameters.Add("@Host2", SqlDbType.VarChar, 20).Value = Db.DbValue(request.Host2);
        command.Parameters.Add("@Host3", SqlDbType.VarChar, 20).Value = Db.DbValue(request.Host3);
        command.Parameters.Add("@QrToken", SqlDbType.VarChar, 100).Value = qrToken;
        command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = user;
        command.Parameters.Add("@Note", SqlDbType.NVarChar, 1000).Value = Db.DbValue(request.Note);
        command.Parameters.Add("@WalkIn", SqlDbType.Bit).Value = request.WalkIn;
        // 應到人數 = 受邀人數；開放非名單人員的會議不算出席率，存 0
        command.Parameters.Add("@ExpectedCount", SqlDbType.Int).Value = request.WalkIn ? 0 : invitedCount;
    }

    internal static async Task<IResult> GetMeetingDetail(string meetingNo, string empNo, IConfiguration configuration)
    {
        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
        await connection.OpenAsync();

        object meeting;
        await using (var command = new SqlCommand(MeetingSelect + " WHERE m.meeting_no = @MeetingNo AND m.deleted = 0;", connection))
        {
            command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
            command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = empNo.Trim();
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return Results.NotFound(new { success = false, message = "找不到會議。" });
            meeting = ReadMeeting(reader);
        }

        var participants = new List<object>();
        const string participantSql = """
            SELECT p.participant_id, p.source, p.emp_no, p.guest_name, p.guest_org,
                   ISNULL(u.CNM, p.guest_name) AS name,
                   ISNULL(u.DPCNM, p.guest_org) AS department,
                   ISNULL(u.DPID, N'') AS department_id,
                   ISNULL(u.DUTNM, ISNULL(p.guest_title, N'')) AS title,
                   a.in_time, a.out_time, a.proxy_emp_no
            FROM dbo.participant p
            LEFT JOIN LineDB.dbo.UserInfo u ON u.SNTOPID = p.emp_no
            LEFT JOIN dbo.attendance a ON a.participant_id = p.participant_id
            WHERE p.meeting_no = @MeetingNo
            ORDER BY p.source, name;
            """;
        await using (var command = new SqlCommand(participantSql, connection))
        {
            command.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var source = Convert.ToInt32(reader["source"]);
                participants.Add(new
                {
                    rowKey = ParticipantHelper.GetRowKey(source, reader["emp_no"], Convert.ToInt32(reader["participant_id"])),
                    empNo = reader["emp_no"] is DBNull ? "" : reader["emp_no"].ToString(),
                    name = reader["name"].ToString()!.Trim(),
                    department = reader["department"].ToString()!.Trim(),
                    departmentId = reader["department_id"].ToString()!.Trim(),
                    title = reader["title"].ToString()!.Trim(),
                    source = ParticipantHelper.SourceName(source),
                    @in = ParticipantHelper.FormatTime(reader["in_time"]),
                    @out = ParticipantHelper.FormatTime(reader["out_time"]),
                    proxyEmpNo = reader["proxy_emp_no"] is DBNull ? "" : reader["proxy_emp_no"].ToString()
                });
            }
        }

        return Results.Ok(new { success = true, meeting, participants });
    }

    // 會議清單和會議詳細共用的 SELECT（@User 是目前登入的人）
    internal const string MeetingSelect = """
        SELECT m.meeting_no, m.name, m.subtitle, m.start_time, m.end_time,
               m.location_type, m.room_id, m.location, r.room_name,
               m.host1, m.host2, m.host3,
               u1.CNM AS host1_name, u2.CNM AS host2_name, u3.CNM AS host3_name,
               m.qr_token, m.note, m.walk_in, m.expected_count,
               m.create_user, m.create_time, m.update_time, m.version,
               (SELECT COUNT(*) FROM dbo.participant p WHERE p.meeting_no = m.meeting_no) AS participant_count,
               CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.participant p
                                      JOIN dbo.attendance a ON a.participant_id = p.participant_id
                                      WHERE p.meeting_no = m.meeting_no) THEN 1 ELSE 0 END AS BIT) AS has_attendance,
               CASE WHEN @User IN (m.host1, m.host2, m.host3, m.create_user) THEN 'host'
                    WHEN EXISTS (SELECT 1 FROM dbo.participant p WHERE p.meeting_no = m.meeting_no AND p.emp_no = @User) THEN 'participant'
                    ELSE 'none' END AS relation,
               CAST(CASE WHEN m.create_user = @User THEN 1 ELSE 0 END AS BIT) AS is_creator
        FROM dbo.meeting m
        LEFT JOIN dbo.room r ON r.room_id = m.room_id
        LEFT JOIN LineDB.dbo.UserInfo u1 ON u1.SNTOPID = m.host1
        LEFT JOIN LineDB.dbo.UserInfo u2 ON u2.SNTOPID = m.host2
        LEFT JOIN LineDB.dbo.UserInfo u3 ON u3.SNTOPID = m.host3

        """;

    internal static object ReadMeeting(SqlDataReader reader)
    {
        string Text(string column) => reader[column] is DBNull ? "" : reader[column].ToString()!.Trim();

        var start = Convert.ToDateTime(reader["start_time"]);
        var end = Convert.ToDateTime(reader["end_time"]);
        var locationType = Convert.ToInt32(reader["location_type"]);
        var location = locationType switch
        {
            1 => Text("room_name") != "" ? Text("room_name") : Text("room_id"),
            2 => Text("location"),
            _ => "無"
        };
        // 主持人沒有對應到員工資料時，至少顯示員工編號
        var hostNames = new[] { ("host1", "host1_name"), ("host2", "host2_name"), ("host3", "host3_name") }
            .Where(x => Text(x.Item1) != "")
            .Select(x => Text(x.Item2) != "" ? Text(x.Item2) : Text(x.Item1))
            .ToArray();
        var isCreator = Convert.ToBoolean(reader["is_creator"]);
        var hasAttendance = Convert.ToBoolean(reader["has_attendance"]);

        return new
        {
            meetingNo = Text("meeting_no"),
            name = Text("name"),
            subtitle = Text("subtitle"),
            date = start.ToString("yyyy-MM-dd"),
            start = start.ToString("HH:mm"),
            end = end.ToString("HH:mm"),
            startTime = start.ToString("yyyy-MM-ddTHH:mm:ss"),
            endTime = end.ToString("yyyy-MM-ddTHH:mm:ss"),
            signInOpenAt = start.AddMinutes(-SignInRule.OpenMinutesBeforeStart).ToString("yyyy-MM-ddTHH:mm:ss"),
            locationType,
            roomId = Text("room_id"),
            location,
            host1 = Text("host1"),
            host2 = Text("host2"),
            host3 = Text("host3"),
            hosts = hostNames,
            relation = Text("relation"),
            qrToken = Text("qr_token"),
            note = Text("note"),
            walkIn = Convert.ToBoolean(reader["walk_in"]),
            expectedCount = Convert.ToInt32(reader["expected_count"]),
            participantCount = Convert.ToInt32(reader["participant_count"]),
            updateTime = reader["update_time"] is DBNull ? reader["create_time"] : reader["update_time"],
            version = Convert.ToBase64String((byte[])reader["version"]),
            isCreator,
            hasAttendance,
            canDelete = MeetingRule.CanDelete(isCreator, hasAttendance)
        };
    }
}
