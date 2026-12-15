namespace MeetingCheckin;

internal static class LineEndpoints
{
    public static void MapLineEndpoints(this WebApplication app)
    {
        // 前端初始化 LIFF 需要 LIFF ID。它會出現在網頁原始碼中，本來就不是機密；
        // Channel secret 不在此提供，也不應放進前端。
        app.MapGet("/api/liff/config", (IConfiguration configuration) =>
        {
            var liffId = configuration["LineLiff:LiffId"];
            return string.IsNullOrWhiteSpace(liffId)
                ? Results.Json(new { success = false, code = "LIFF_NOT_CONFIGURED", message = "尚未設定 LineLiff:LiffId。" }, statusCode: 503)
                : Results.Ok(new { success = true, liffId = liffId.Trim() });
        }).AllowAnonymous();

        // 首次使用 LINE 簽到時，以院內帳號密碼將 LINE 身分綁定到員工編號。
        // 僅憑員工編號即可綁定會讓任何人冒用他人身分，因此這裡要求通過登入驗證。
        app.MapPost("/api/liff/bind", async (
            LiffBindRequest request,
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration) =>
        {
            var verification = await VerifyLineIdToken(httpClientFactory, configuration, request.IdToken);
            if (!verification.Ok)
                return Results.Json(new { success = false, code = "INVALID_ID_TOKEN", message = verification.Error }, statusCode: 401);

            var account = request.Account?.Trim().ToUpperInvariant() ?? "";
            var password = request.Password ?? "";
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(password))
                return Results.BadRequest(new { success = false, message = "請輸入院內帳號與密碼。" });
            if (LoginThrottle.IsLocked(account))
                return LoginThrottle.LockedResult();

            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
            await connection.OpenAsync();

            string empNo;
            await using (var loginCommand = new SqlCommand("dbo.Login_Check", connection) { CommandType = CommandType.StoredProcedure })
            {
                loginCommand.Parameters.Add("@LogAccount", SqlDbType.NVarChar, 100).Value = account;
                loginCommand.Parameters.Add("@LogPASS", SqlDbType.NVarChar, 200).Value = password;
                var messageParameter = new SqlParameter("@RetuenMsg", SqlDbType.NVarChar, 500) { Direction = ParameterDirection.Output };
                var nameParameter = new SqlParameter("@cnm", SqlDbType.NVarChar, 100) { Direction = ParameterDirection.Output };
                var departmentParameter = new SqlParameter("@dpid", SqlDbType.NVarChar, 50) { Direction = ParameterDirection.Output };
                var idnoParameter = new SqlParameter("@idno", SqlDbType.NVarChar, 50) { Direction = ParameterDirection.Output };
                var operatorParameter = new SqlParameter("@opid", SqlDbType.NVarChar, 50) { Direction = ParameterDirection.Output };
                loginCommand.Parameters.AddRange([messageParameter, nameParameter, departmentParameter, idnoParameter, operatorParameter]);
                await loginCommand.ExecuteNonQueryAsync();

                if (!Db.Output(messageParameter).StartsWith("True", StringComparison.OrdinalIgnoreCase))
                {
                    LoginThrottle.RecordFailure(account);
                    return Results.Json(new { success = false, message = "帳號或密碼輸入錯誤。" }, statusCode: 401);
                }
                LoginThrottle.Reset(account);
                empNo = Db.Output(operatorParameter);
            }

            if (string.IsNullOrWhiteSpace(empNo))
                return Results.Json(new { success = false, message = "登入成功，但未取得員工編號。" }, statusCode: 500);

            // 一個 LINE 帳號只能綁定一位員工，改綁與清除舊對應都在 dbo.BindLineUser 內以交易完成。
            // 應用程式帳號對 dbo.UserInfo 只有 SELECT，寫入一律經由預存程序。
            try
            {
                await using var bindCommand = new SqlCommand("dbo.BindLineUser", connection) { CommandType = CommandType.StoredProcedure };
                bindCommand.Parameters.Add("@LineUserID", SqlDbType.NVarChar, 100).Value = verification.LineUserId;
                bindCommand.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = empNo;
                await bindCommand.ExecuteNonQueryAsync();
            }
            catch (SqlException exception)
            {
                app.Logger.LogError(exception, "綁定 LINE 帳號失敗，員工編號 {EmpNo}", empNo);
                return Results.Json(new { success = false, message = "綁定失敗，請稍後再試或聯絡系統管理員。" }, statusCode: 500);
            }

            return Results.Ok(new { success = true, empNo, message = "已完成綁定。" });
        }).AllowAnonymous();

        // 掃 QR Code 進入會議：向 LINE 驗證身分，有綁定員工的是院內人員，沒有的是訪客
        app.MapPost("/api/liff/meeting/authorize", async (
            LiffAuthRequest request, IDataProtectionProvider provider, IHttpClientFactory httpClientFactory, IConfiguration configuration) =>
        {
            if (request.Type != "meeting" || string.IsNullOrWhiteSpace(request.QrToken))
                return Results.BadRequest(new { success = false, message = "QR Code 內容不正確。" });
            var verification = await VerifyLineIdToken(httpClientFactory, configuration, request.IdToken);
            if (!verification.Ok)
                return Results.Json(new { success = false, code = "INVALID_ID_TOKEN", message = verification.Error }, statusCode: 401);

            var staff = await FindStaff(configuration, "UserID", verification.LineUserId);
            return staff != null
                ? await EnterMeeting(provider, configuration, request.QrToken, staff, null)
                : await EnterMeeting(provider, configuration, request.QrToken, null, QrToken.MakeGuestKey(verification.LineUserId));
        }).AllowAnonymous();

        // 訪客第一次進入開放式會議時填寫單位、姓名、職稱
        app.MapPost("/api/meetings/{meetingNo}/guest-profile", async (
            string meetingNo, GuestProfileRequest request, HttpRequest httpRequest, IDataProtectionProvider provider, IConfiguration configuration) =>
        {
            var session = MobileSession.Read(httpRequest, provider);
            if (session == null || session.MeetingNo != meetingNo.Trim() || !session.IsGuest)
                return MobileSession.SessionExpired();

            var name = request.Name?.Trim() ?? "";
            var org = request.Organization?.Trim() ?? "";
            var title = request.Title?.Trim() ?? "";
            if (name == "" || org == "" || title == "")
                return Results.BadRequest(new { success = false, message = "請填寫單位、姓名和職稱。" });

            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
            await connection.OpenAsync();
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable);
            try
            {
                DateTime end;
                await using (var check = new SqlCommand("""
                    SELECT end_time, walk_in FROM dbo.meeting WITH (UPDLOCK, HOLDLOCK)
                    WHERE meeting_no = @MeetingNo AND qr_token = @QrToken AND deleted = 0;
                    """, connection, tx))
                {
                    check.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                    check.Parameters.Add("@QrToken", SqlDbType.VarChar, 100).Value = session.QrToken;
                    await using var reader = await check.ExecuteReaderAsync();
                    if (!await reader.ReadAsync()) throw new InvalidOperationException("找不到會議，或 QR Code 已經更新。");
                    if (!Convert.ToBoolean(reader["walk_in"])) throw new InvalidOperationException("這場會議不開放非名單人員加入。");
                    end = Convert.ToDateTime(reader["end_time"]);
                }
                if (TaipeiTime.Now > end.AddMinutes(SignInRule.CloseMinutesAfterEnd))
                    throw new InvalidOperationException("會議已經結束。");

                // 同一位訪客在一場會議只有一列（ux_participant_guest），改資料就更新那一列
                await using (var save = new SqlCommand("""
                    UPDATE dbo.participant
                    SET guest_name = @Name, guest_org = @Org, guest_title = @Title, update_time = GETDATE()
                    WHERE meeting_no = @MeetingNo AND guest_key = @GuestKey;

                    IF @@ROWCOUNT = 0
                        INSERT dbo.participant (meeting_no, source, guest_key, guest_name, guest_org, guest_title)
                        VALUES (@MeetingNo, 3, @GuestKey, @Name, @Org, @Title);
                    """, connection, tx))
                {
                    save.Parameters.Add("@MeetingNo", SqlDbType.VarChar, 20).Value = meetingNo.Trim();
                    save.Parameters.Add("@GuestKey", SqlDbType.VarChar, 20).Value = session.Id;
                    save.Parameters.Add("@Name", SqlDbType.NVarChar, 100).Value = name;
                    save.Parameters.Add("@Org", SqlDbType.NVarChar, 200).Value = org;
                    save.Parameters.Add("@Title", SqlDbType.NVarChar, 100).Value = title;
                    await save.ExecuteNonQueryAsync();
                }
                await tx.CommitAsync();

                var newSession = MobileSession.Create(provider, true, session.Id, meetingNo, session.QrToken, end, name, org, title);
                return Results.Ok(new
                {
                    success = true,
                    mobileSession = newSession,
                    user = new { empNo = "", name, department = org, title, isGuest = true }
                });
            }
            catch (Exception ex)
            {
                await tx.RollbackAsync();
                return Results.Json(new { success = false, message = Db.GetErrorMessage(ex) }, statusCode: 400);
            }
        }).AllowAnonymous();

        // 開發用：不經過 LINE，直接用員工編號或訪客身分進入會議
        if (app.Environment.IsDevelopment())
        {
            app.MapPost("/api/dev/mobile-session", async (DevMobileSessionRequest request, IDataProtectionProvider provider, IConfiguration configuration) =>
            {
                var staff = await FindStaff(configuration, "SNTOPID", request.EmpNo?.Trim() ?? "");
                if (staff == null)
                    return Results.NotFound(new { success = false, message = "找不到這個員工編號。" });
                return await EnterMeeting(provider, configuration, request.QrToken ?? "", staff, null);
            }).AllowAnonymous();

            app.MapPost("/api/dev/mobile-guest-session", async (DevMobileGuestSessionRequest request, IDataProtectionProvider provider, IConfiguration configuration) =>
                await EnterMeeting(provider, configuration, request.QrToken ?? "", null, QrToken.MakeGuestKey("UDEVUNLINKED000000000000000000001")))
                .AllowAnonymous();
        }
    }

    private record Staff(string EmpNo, string Name, string DepartmentId, string Department, string Title);

    // column 是 UserID（LINE 使用者代號）或 SNTOPID（員工編號）
    private static async Task<Staff?> FindStaff(IConfiguration configuration, string column, string value)
    {
        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
        await connection.OpenAsync();
        await using var command = new SqlCommand($"""
            SELECT SNTOPID, CNM, DPID, DPCNM, ISNULL(DUTNM, N'') AS DUTNM
            FROM dbo.UserInfo
            WHERE {column} = @Value;
            """, connection);
        command.Parameters.Add("@Value", SqlDbType.NVarChar, 100).Value = value;
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        return new Staff(reader["SNTOPID"].ToString()!.Trim(), reader["CNM"].ToString()!.Trim(), reader["DPID"].ToString()!.Trim(),
            reader["DPCNM"].ToString()!.Trim(), reader["DUTNM"].ToString()!.Trim());
    }

    // 院內人員傳 staff，訪客傳 guestKey。檢查能不能進這場會議，發手機簽到憑證
    private static async Task<IResult> EnterMeeting(IDataProtectionProvider provider, IConfiguration configuration,
        string qrToken, Staff? staff, string? guestKey)
    {
        await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
        await connection.OpenAsync();

        object meeting;
        string meetingNo, relation;
        DateTime end;
        bool walkIn;
        await using (var command = new SqlCommand(MeetingEndpoints.MeetingSelect + " WHERE m.qr_token = @QrToken AND m.deleted = 0;", connection))
        {
            command.Parameters.Add("@QrToken", SqlDbType.VarChar, 100).Value = qrToken.Trim();
            command.Parameters.Add("@User", SqlDbType.VarChar, 20).Value = staff?.EmpNo ?? "";
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return Results.NotFound(new { success = false, code = "MEETING_NOT_FOUND", message = "QR Code 無效，或找不到會議。" });
            meetingNo = reader["meeting_no"].ToString()!;
            relation = reader["relation"].ToString()!;
            end = Convert.ToDateTime(reader["end_time"]);
            walkIn = Convert.ToBoolean(reader["walk_in"]);
            meeting = MeetingEndpoints.ReadMeeting(reader);
        }

        // 不在名單上的人（含訪客）只能進開放式會議；沒綁定的人可以先綁定院內帳號
        if (staff == null && !walkIn)
            return Results.Json(new { success = false, code = "ACCOUNT_NOT_LINKED", message = "這場會議只限名單內的院內人員，請先綁定院內帳號。" }, statusCode: 403);
        if (relation == "none" && !walkIn)
            return Results.Json(new { success = false, code = "NOT_INVITED", message = "這場會議不開放非名單人員加入。" }, statusCode: 403);
        if (TaipeiTime.Now > end.AddMinutes(SignInRule.CloseMinutesAfterEnd))
            return Results.Json(new { success = false, code = "MEETING_CLOSED", message = "這場會議已經結束。" }, statusCode: 410);

        if (staff != null)
        {
            return Results.Ok(new
            {
                success = true,
                requiresProfile = false,
                mobileSession = MobileSession.Create(provider, false, staff.EmpNo, meetingNo, qrToken, end),
                user = new { staff.EmpNo, staff.Name, staff.DepartmentId, staff.Department, staff.Title, isGuest = false },
                meeting
            });
        }

        // 訪客再掃一次（例如回來簽退）時，帶出上次填的資料
        var profile = await ParticipantHelper.FindGuestProfile(connection, meetingNo, guestKey!);
        return Results.Ok(new
        {
            success = true,
            requiresProfile = profile == null,
            mobileSession = MobileSession.Create(provider, true, guestKey!, meetingNo, qrToken, end,
                profile?.Name, profile?.Organization, profile?.Title),
            user = new { empNo = "", name = profile?.Name ?? "", department = profile?.Organization ?? "", title = profile?.Title ?? "", isGuest = true },
            meeting
        });
    }

    // 向 LINE 驗證前端送來的 ID Token，確認簽章與來源 channel，並取回 LINE 使用者代號（sub）。
    // 不信任前端或網址宣稱的身分，這是 LINE 官方建議的做法。
    internal static async Task<(bool Ok, string LineUserId, string DisplayName, string Error)> VerifyLineIdToken(
        IHttpClientFactory httpClientFactory, IConfiguration configuration, string? idToken)
    {
        if (string.IsNullOrWhiteSpace(idToken))
            return (false, "", "", "缺少 LINE 身分驗證資料，請重新由 LINE 進入會議。");

        var channelId = configuration["LineLiff:ChannelId"];
        if (string.IsNullOrWhiteSpace(channelId))
            return (false, "", "", "尚未設定 LineLiff:ChannelId，無法驗證 LINE 身分。");

        var client = httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);

        HttpResponseMessage response;
        try
        {
            response = await client.PostAsync("https://api.line.me/oauth2/v2.1/verify",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["id_token"] = idToken.Trim(),
                    ["client_id"] = channelId.Trim()
                }));
        }
        catch (Exception)
        {
            return (false, "", "", "無法連線至 LINE 驗證服務，請稍後再試。");
        }

        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            return (false, "", "", "LINE 身分驗證失敗，請重新由 LINE 進入會議。");

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            // aud 必須等於本系統的 channel，避免接受其他 channel 簽發的 token。
            if (!root.TryGetProperty("aud", out var audience)
                || !string.Equals(audience.GetString()?.Trim(), channelId.Trim(), StringComparison.Ordinal))
                return (false, "", "", "LINE 身分驗證失敗，請重新由 LINE 進入會議。");

            var subject = root.TryGetProperty("sub", out var sub) ? sub.GetString()?.Trim() ?? "" : "";
            if (string.IsNullOrWhiteSpace(subject))
                return (false, "", "", "LINE 身分驗證失敗，請重新由 LINE 進入會議。");

            var displayName = root.TryGetProperty("name", out var name) ? name.GetString()?.Trim() ?? "" : "";
            return (true, subject, displayName, "");
        }
        catch (JsonException)
        {
            return (false, "", "", "LINE 身分驗證失敗，請重新由 LINE 進入會議。");
        }
    }

}
