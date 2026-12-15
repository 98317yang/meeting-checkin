/*
  Meeting check-in system: local mock database (schema)

  The original system ran against a hospital's internal databases, which are not
  available outside that environment. This script recreates only the tables and
  stored procedures the application uses, so the project can run locally.

    LineDB       employee directory + login (mock of the hospital's HR/LINE data)
    LineMeeting  meetings, participants, attendance, meeting rooms

  The script is idempotent: running it again does not drop existing data.
  Run with sqlcmd and pass the app login password as a variable:
    sqlcmd ... -v APP_DB_PASSWORD="..." -i 01-schema.sql
*/

SET NOCOUNT ON;
-- Required for filtered indexes; sqlcmd turns QUOTED_IDENTIFIER off by default.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO

IF DB_ID(N'LineDB') IS NULL CREATE DATABASE LineDB;
GO
IF DB_ID(N'LineMeeting') IS NULL CREATE DATABASE LineMeeting;
GO

/* ===================================================================== */
/*  LineDB                                                               */
/* ===================================================================== */
USE LineDB;
GO

-- Employee directory. Column names follow the original HR view
-- (SNTOPID = employee no., CNM = name, DPID/DPCNM = department, DUTNM = job title).
IF OBJECT_ID(N'dbo.UserInfo', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UserInfo
    (
        SNTOPID VARCHAR(20)   NOT NULL CONSTRAINT PK_UserInfo PRIMARY KEY,
        CNM     NVARCHAR(50)  NOT NULL,
        DPID    NVARCHAR(20)  NOT NULL,
        DPCNM   NVARCHAR(50)  NOT NULL,
        DUTNM   NVARCHAR(50)  NULL,
        UserID  NVARCHAR(100) NULL   -- LINE user ID, filled after the employee links their LINE account
    );

    CREATE UNIQUE INDEX UX_UserInfo_UserID ON dbo.UserInfo (UserID) WHERE UserID IS NOT NULL;
    CREATE INDEX IX_UserInfo_DPID ON dbo.UserInfo (DPID);
END
GO

-- Login accounts. Passwords are stored as salted SHA-256 hashes, never as plain text.
IF OBJECT_ID(N'dbo.LoginAccount', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.LoginAccount
    (
        Account      NVARCHAR(50)   NOT NULL CONSTRAINT PK_LoginAccount PRIMARY KEY,
        SNTOPID      VARCHAR(20)    NOT NULL CONSTRAINT FK_LoginAccount_UserInfo REFERENCES dbo.UserInfo (SNTOPID),
        PasswordSalt VARBINARY(16)  NOT NULL,
        PasswordHash VARBINARY(32)  NOT NULL,
        IsActive     BIT            NOT NULL CONSTRAINT DF_LoginAccount_IsActive DEFAULT (1)
    );
END
GO

-- Helper used by the seed script (and by you) to set or reset a password.
CREATE OR ALTER PROCEDURE dbo.SetLoginPassword
    @Account  NVARCHAR(50),
    @SNTOPID  VARCHAR(20),
    @Password NVARCHAR(200)
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Salt VARBINARY(16) = CRYPT_GEN_RANDOM(16);
    DECLARE @Hash VARBINARY(32) = HASHBYTES('SHA2_256', @Salt + CONVERT(VARBINARY(400), @Password));
    DECLARE @NormalizedAccount NVARCHAR(50) = UPPER(LTRIM(RTRIM(@Account)));

    IF EXISTS (SELECT 1 FROM dbo.LoginAccount WHERE Account = @NormalizedAccount)
        UPDATE dbo.LoginAccount
        SET SNTOPID = @SNTOPID, PasswordSalt = @Salt, PasswordHash = @Hash, IsActive = 1
        WHERE Account = @NormalizedAccount;
    ELSE
        INSERT dbo.LoginAccount (Account, SNTOPID, PasswordSalt, PasswordHash)
        VALUES (@NormalizedAccount, @SNTOPID, @Salt, @Hash);
END
GO

-- Same signature as the hospital's procedure the app calls.
-- Output: @RetuenMsg starts with 'True' or 'False' (spelling kept from the original interface).
CREATE OR ALTER PROCEDURE dbo.Login_Check
    @LogAccount NVARCHAR(100),
    @LogPASS    NVARCHAR(200),
    @RetuenMsg  NVARCHAR(500) OUTPUT,
    @cnm        NVARCHAR(100) OUTPUT,
    @dpid       NVARCHAR(50)  OUTPUT,
    @idno       NVARCHAR(50)  OUTPUT,
    @opid       NVARCHAR(50)  OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT @RetuenMsg = N'False', @cnm = NULL, @dpid = NULL, @idno = NULL, @opid = NULL;

    DECLARE @Salt VARBINARY(16), @Hash VARBINARY(32), @EmpNo VARCHAR(20);

    SELECT @Salt = a.PasswordSalt, @Hash = a.PasswordHash, @EmpNo = a.SNTOPID
    FROM dbo.LoginAccount AS a
    WHERE a.Account = UPPER(LTRIM(RTRIM(@LogAccount))) AND a.IsActive = 1;

    IF @EmpNo IS NULL
       OR HASHBYTES('SHA2_256', @Salt + CONVERT(VARBINARY(400), @LogPASS)) <> @Hash
        RETURN;

    SELECT @RetuenMsg = N'True',
           @cnm  = u.CNM,
           @dpid = u.DPID,
           @opid = u.SNTOPID
    FROM dbo.UserInfo AS u
    WHERE u.SNTOPID = @EmpNo;
    -- @idno (national ID) is intentionally never returned by this mock.
END
GO

-- 將 LINE 使用者代號綁定到員工編號。一個 LINE 帳號只能對應一位員工，
-- 因此改綁時先清除舊的對應。應用程式帳號對 dbo.UserInfo 只有 SELECT，
-- 所有寫入都經由這個預存程序（依 SQL Server 所有權鏈結取得權限）。
CREATE OR ALTER PROCEDURE dbo.BindLineUser
    @LineUserID NVARCHAR(100),
    @EmpNo VARCHAR(20)
AS
BEGIN
    SET NOCOUNT ON;
    -- 任何錯誤都讓整個交易回復，不會留下未結束的交易。
    SET XACT_ABORT ON;

    SET @LineUserID = NULLIF(LTRIM(RTRIM(@LineUserID)), N'');
    SET @EmpNo = NULLIF(LTRIM(RTRIM(@EmpNo)), '');

    IF @LineUserID IS NULL OR @EmpNo IS NULL
    BEGIN
        RAISERROR(N'BindLineUser: 缺少 LINE 使用者代號或員工編號。', 16, 1);
        RETURN;
    END

    DECLARE @matched INT;

    BEGIN TRANSACTION;

    UPDATE dbo.UserInfo
    SET UserID = NULL
    WHERE UserID = @LineUserID
      AND SNTOPID <> @EmpNo;

    UPDATE dbo.UserInfo
    SET UserID = @LineUserID
    WHERE SNTOPID = @EmpNo;

    SET @matched = @@ROWCOUNT;

    IF @matched = 0
    BEGIN
        ROLLBACK TRANSACTION;
        RAISERROR(N'BindLineUser: 查無此員工編號。', 16, 1);
        RETURN;
    END

    COMMIT TRANSACTION;
END
GO

/* ===================================================================== */
/*  LineMeeting                                                          */
/* ===================================================================== */
USE LineMeeting;
GO

IF OBJECT_ID(N'dbo.room', N'U') IS NULL
    CREATE TABLE dbo.room
    (
        room_id   NVARCHAR(20)  NOT NULL CONSTRAINT pk_room PRIMARY KEY,
        room_name NVARCHAR(100) NOT NULL
    );
GO

-- meeting_no：年月 + 4 碼流水號，例如 2026110001
-- location_type：0 無、1 會議室（room_id）、2 自行輸入（location）
-- walk_in：開放非名單人員加入，這種會議不算出席率
IF OBJECT_ID(N'dbo.meeting', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.meeting
    (
        meeting_no     VARCHAR(20)    NOT NULL CONSTRAINT pk_meeting PRIMARY KEY,
        name           NVARCHAR(100)  NOT NULL,
        subtitle       NVARCHAR(100)  NULL,
        start_time     DATETIME2(0)   NOT NULL,
        end_time       DATETIME2(0)   NOT NULL,
        location_type  TINYINT        NOT NULL DEFAULT (0),
        room_id        NVARCHAR(20)   NULL CONSTRAINT fk_meeting_room REFERENCES dbo.room (room_id),
        location       NVARCHAR(200)  NULL,
        host1          VARCHAR(20)    NOT NULL,
        host2          VARCHAR(20)    NULL,
        host3          VARCHAR(20)    NULL,
        qr_token       VARCHAR(100)   NOT NULL,
        note           NVARCHAR(1000) NULL,
        walk_in        BIT            NOT NULL DEFAULT (0),
        expected_count INT            NOT NULL DEFAULT (0),
        create_user    VARCHAR(20)    NOT NULL,
        create_time    DATETIME2(0)   NOT NULL DEFAULT (GETDATE()),
        update_user    VARCHAR(20)    NULL,
        update_time    DATETIME2(0)   NULL,
        deleted        BIT            NOT NULL DEFAULT (0),
        delete_user    VARCHAR(20)    NULL,
        delete_time    DATETIME2(0)   NULL,
        version        ROWVERSION     NOT NULL,   -- 編輯時檢查有沒有被別人先改過
        CHECK (end_time > start_time),
        CHECK ((location_type = 0 AND room_id IS NULL AND location IS NULL)
            OR (location_type = 1 AND room_id IS NOT NULL AND location IS NULL)
            OR (location_type = 2 AND room_id IS NULL AND location IS NOT NULL))
    );

    CREATE UNIQUE INDEX ux_meeting_qr_token ON dbo.meeting (qr_token);
    CREATE INDEX ix_meeting_start_time ON dbo.meeting (start_time);
END
GO

-- 會議的參加者
-- source：1 受邀、2 院內人員現場加入、3 訪客（只有 1 算在應到人數）
-- 院內人員用 emp_no，訪客用 guest_key（LINE user ID 的雜湊）
IF OBJECT_ID(N'dbo.participant', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.participant
    (
        participant_id INT IDENTITY(1, 1) NOT NULL CONSTRAINT pk_participant PRIMARY KEY,
        meeting_no     VARCHAR(20)    NOT NULL CONSTRAINT fk_participant_meeting REFERENCES dbo.meeting (meeting_no),
        source         TINYINT        NOT NULL,
        emp_no         VARCHAR(20)    NULL,
        guest_key      VARCHAR(20)    NULL,
        guest_name     NVARCHAR(100)  NULL,
        guest_org      NVARCHAR(200)  NULL,
        guest_title    NVARCHAR(100)  NULL,
        reason         NVARCHAR(500)  NULL,   -- 未出席原因
        create_user    VARCHAR(20)    NULL,   -- 訪客自己登記時是 NULL
        create_time    DATETIME2(0)   NOT NULL DEFAULT (GETDATE()),
        update_user    VARCHAR(20)    NULL,
        update_time    DATETIME2(0)   NULL,
        CHECK ((source IN (1, 2) AND emp_no IS NOT NULL AND guest_key IS NULL)
            OR (source = 3 AND emp_no IS NULL AND guest_key IS NOT NULL AND guest_name IS NOT NULL))
    );

    CREATE UNIQUE INDEX ux_participant_emp ON dbo.participant (meeting_no, emp_no) WHERE emp_no IS NOT NULL;
    CREATE UNIQUE INDEX ux_participant_guest ON dbo.participant (meeting_no, guest_key) WHERE guest_key IS NOT NULL;
END
GO

-- 簽到紀錄，一個參加者最多一筆；proxy_emp_no 是代簽的人
IF OBJECT_ID(N'dbo.attendance', N'U') IS NULL
    CREATE TABLE dbo.attendance
    (
        participant_id INT          NOT NULL
            CONSTRAINT pk_attendance PRIMARY KEY
            CONSTRAINT fk_attendance_participant REFERENCES dbo.participant (participant_id),
        in_time        DATETIME2(0) NOT NULL,
        out_time       DATETIME2(0) NULL,
        proxy_emp_no   VARCHAR(20)  NULL,
        update_user    VARCHAR(20)  NULL,   -- 訪客自己簽到時是 NULL
        update_time    DATETIME2(0) NULL,
        CHECK (out_time IS NULL OR out_time >= in_time)
    );
GO

-- 簽到紀錄的修改歷程，每筆存「改完之後」的內容（刪除時存被刪掉的內容）
-- action：I 新增、U 修改、D 刪除；via：sheet 簽到單、mobile 手機、proxy 代簽
IF OBJECT_ID(N'dbo.attendance_log', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.attendance_log
    (
        log_id         BIGINT IDENTITY(1, 1) NOT NULL CONSTRAINT pk_attendance_log PRIMARY KEY,
        participant_id INT          NOT NULL,
        action         CHAR(1)      NOT NULL,
        in_time        DATETIME2(0) NULL,
        out_time       DATETIME2(0) NULL,
        proxy_emp_no   VARCHAR(20)  NULL,
        via            VARCHAR(10)  NOT NULL,
        create_user    VARCHAR(20)  NULL,
        create_time    DATETIME2(0) NOT NULL DEFAULT (GETDATE())
    );

    CREATE INDEX ix_attendance_log_participant ON dbo.attendance_log (participant_id);
END
GO

/* ===================================================================== */
/*  Application login (least privilege, instead of using sa)             */
/* ===================================================================== */
USE master;
GO

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'meeting_app')
    CREATE LOGIN meeting_app WITH PASSWORD = N'$(APP_DB_PASSWORD)', CHECK_POLICY = ON;
ELSE
    ALTER LOGIN meeting_app WITH PASSWORD = N'$(APP_DB_PASSWORD)';
GO

USE LineDB;
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'meeting_app')
    CREATE USER meeting_app FOR LOGIN meeting_app;
-- Read the directory and run the two procedures; no direct access to password hashes.
GRANT SELECT ON dbo.UserInfo TO meeting_app;
GRANT EXECUTE ON dbo.Login_Check TO meeting_app;
GRANT EXECUTE ON dbo.BindLineUser TO meeting_app;
GO

USE LineMeeting;
GO
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'meeting_app')
    CREATE USER meeting_app FOR LOGIN meeting_app;
ALTER ROLE db_datareader ADD MEMBER meeting_app;
ALTER ROLE db_datawriter ADD MEMBER meeting_app;
GO
