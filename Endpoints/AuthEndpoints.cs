namespace MeetingCheckin;

internal static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/login", async (LoginRequest request, HttpContext httpContext, IConfiguration configuration) =>
        {
            var account = request.Account?.Trim().ToUpperInvariant();
            var password = request.Password ?? "";

            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(password))
            {
                return Results.BadRequest(new { success = false, message = "請輸入帳號與密碼。" });
            }

            if (LoginThrottle.IsLocked(account))
                return LoginThrottle.LockedResult();

            try
            {
                await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
                await using var command = new SqlCommand("dbo.Login_Check", connection)
                {
                    CommandType = CommandType.StoredProcedure,
                    CommandTimeout = 30
                };

                command.Parameters.Add("@LogAccount", SqlDbType.NVarChar, 100).Value = account;
                command.Parameters.Add("@LogPASS", SqlDbType.NVarChar, 200).Value = password;

                var messageParameter = new SqlParameter("@RetuenMsg", SqlDbType.NVarChar, 500)
                {
                    Direction = ParameterDirection.Output
                };
                var nameParameter = new SqlParameter("@cnm", SqlDbType.NVarChar, 100)
                {
                    Direction = ParameterDirection.Output
                };
                var departmentParameter = new SqlParameter("@dpid", SqlDbType.NVarChar, 50)
                {
                    Direction = ParameterDirection.Output
                };
                var idnoParameter = new SqlParameter("@idno", SqlDbType.NVarChar, 50)
                {
                    Direction = ParameterDirection.Output
                };
                var operatorIdParameter = new SqlParameter("@opid", SqlDbType.NVarChar, 50)
                {
                    Direction = ParameterDirection.Output
                };

                command.Parameters.AddRange([
                    messageParameter,
                    nameParameter,
                    departmentParameter,
                    idnoParameter,
                    operatorIdParameter
                ]);

                await connection.OpenAsync();
                await command.ExecuteNonQueryAsync();

                var loginMessage = Db.Output(messageParameter);
                var name = Db.Output(nameParameter);
                var departmentId = Db.Output(departmentParameter);
                var employeeId = Db.Output(operatorIdParameter);

                // Login_Check 回傳 True 開頭代表成功
                if (!loginMessage.StartsWith("True", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(employeeId))
                {
                    LoginThrottle.RecordFailure(account);
                    return Results.Json(new { success = false, message = "帳號或密碼輸入錯誤。" }, statusCode: 401);
                }
                LoginThrottle.Reset(account);

                // 科別名稱、職稱
                var department = "";
                var title = "";
                await using (var userCommand = new SqlCommand("SELECT DPCNM, DUTNM FROM dbo.UserInfo WHERE SNTOPID = @EmployeeNo", connection))
                {
                    userCommand.Parameters.Add("@EmployeeNo", SqlDbType.VarChar, 20).Value = employeeId;
                    await using var reader = await userCommand.ExecuteReaderAsync();
                    if (await reader.ReadAsync())
                    {
                        department = reader["DPCNM"] is DBNull ? "" : reader["DPCNM"].ToString()!.Trim();
                        title = reader["DUTNM"] is DBNull ? "" : reader["DUTNM"].ToString()!.Trim();
                    }
                }

                // 登入 cookie，之後的 API 從這裡拿員工編號
                var identity = new ClaimsIdentity(
                    [new Claim(RequestHelper.EmployeeNoClaim, employeeId), new Claim(ClaimTypes.Name, name ?? "")],
                    CookieAuthenticationDefaults.AuthenticationScheme);
                await httpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

                return Results.Ok(new
                {
                    success = true,
                    message = "登入成功",
                    user = new
                    {
                        account,
                        name,
                        employeeId,
                        sntopid = employeeId,
                        department = department,
                        departmentId = departmentId,
                        dpid = departmentId,
                        dpcnm = department,
                        title,
                        dutnm = title,
                        operatorId = employeeId,
                        userID = employeeId
                    }
                });
            }
            catch (Exception ex)
            {
                httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger("Login").LogError(ex, "登入失敗");
                return Results.Json(new
                {
                    success = false,
                    message = "登入處理發生錯誤，請洽資訊室。"
                }, statusCode: 500);
            }
        }).AllowAnonymous();

        app.MapPost("/api/auth/logout", async (HttpContext httpContext) =>
        {
            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok(new { success = true });
        }).AllowAnonymous();

        app.MapGet("/api/auth/me", (ClaimsPrincipal principal) =>
            Results.Ok(new { success = true, employeeNo = RequestHelper.GetUserId(principal), name = principal.Identity?.Name ?? "" }));
    }

}
