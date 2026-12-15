namespace MeetingCheckin;

// 會議室、部門、人員的查詢（人員資料來自 LineDB.dbo.UserInfo）
internal static class DirectoryEndpoints
{
    private const string PersonColumns = """
        LTRIM(RTRIM(SNTOPID)) AS emp_no,
        LTRIM(RTRIM(CNM)) AS name,
        LTRIM(RTRIM(DPID)) AS department_id,
        LTRIM(RTRIM(DPCNM)) AS department,
        LTRIM(RTRIM(ISNULL(DUTNM, N''))) AS title
        """;

    private static object ReadPerson(SqlDataReader reader) => new
    {
        empNo = reader["emp_no"].ToString(),
        name = reader["name"].ToString(),
        departmentId = reader["department_id"].ToString(),
        department = reader["department"].ToString(),
        title = reader["title"].ToString()
    };

    public static void MapDirectoryEndpoints(this WebApplication app)
    {
        app.MapGet("/api/rooms", async (IConfiguration configuration) =>
        {
            var list = new List<object>();
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineMeetingDb"));
            await connection.OpenAsync();
            await using var command = new SqlCommand("SELECT room_id, room_name FROM dbo.room ORDER BY room_id", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                list.Add(new { roomId = reader["room_id"].ToString(), roomName = reader["room_name"].ToString() });
            return Results.Ok(list);
        });

        app.MapGet("/api/departments", async (IConfiguration configuration) =>
        {
            const string sql = """
                SELECT LTRIM(RTRIM(DPID)) AS department_id, MAX(LTRIM(RTRIM(DPCNM))) AS department
                FROM dbo.UserInfo
                WHERE NULLIF(LTRIM(RTRIM(DPID)), N'') IS NOT NULL
                GROUP BY LTRIM(RTRIM(DPID))
                ORDER BY department_id;
                """;
            var list = new List<object>();
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                list.Add(new { departmentId = reader["department_id"].ToString(), department = reader["department"].ToString() });
            return Results.Ok(list);
        });

        // 某個部門的人員
        app.MapGet("/api/users", async (string departmentId, IConfiguration configuration) =>
        {
            var sql = $"""
                SELECT {PersonColumns}
                FROM dbo.UserInfo
                WHERE DPID = @DepartmentId
                ORDER BY CNM, SNTOPID;
                """;
            var list = new List<object>();
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@DepartmentId", SqlDbType.NVarChar, 50).Value = departmentId.Trim();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                list.Add(ReadPerson(reader));
            return Results.Ok(list);
        });

        // 用姓名或員工編號搜尋，不限部門
        app.MapGet("/api/users/search", async (string? q, IConfiguration configuration) =>
        {
            var keyword = (q ?? "").Trim();
            if (keyword.Length == 0)
                return Results.Ok(Array.Empty<object>());
            if (keyword.Length > 50)
                keyword = keyword[..50];
            var likeValue = keyword.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");

            var sql = $"""
                SELECT TOP (30) {PersonColumns}
                FROM dbo.UserInfo
                WHERE CNM LIKE N'%' + @Keyword + N'%'
                   OR SNTOPID LIKE @Keyword + '%'
                ORDER BY CASE WHEN LTRIM(RTRIM(SNTOPID)) = @Exact OR LTRIM(RTRIM(CNM)) = @Exact THEN 0 ELSE 1 END, DPID, CNM;
                """;
            var list = new List<object>();
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@Keyword", SqlDbType.NVarChar, 120).Value = likeValue;
            command.Parameters.Add("@Exact", SqlDbType.NVarChar, 50).Value = keyword;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                list.Add(ReadPerson(reader));
            return Results.Ok(list);
        });

        app.MapGet("/api/users/{empNo}", async (string empNo, IConfiguration configuration) =>
        {
            var sql = $"SELECT {PersonColumns} FROM dbo.UserInfo WHERE SNTOPID = @EmpNo";
            await using var connection = new SqlConnection(Db.GetConnection(configuration, "LineDb"));
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.Add("@EmpNo", SqlDbType.VarChar, 20).Value = empNo.Trim();
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return Results.NotFound(new { success = false, message = "找不到這位員工。" });
            return Results.Ok(ReadPerson(reader));
        });
    }
}
