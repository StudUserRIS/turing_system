// Turing_Backend/Database/DatabaseInitializer.cs
using Dapper;

namespace Turing_Backend.Database;

public static class DatabaseInitializer
{
    public static void Initialize(DbConnectionFactory factory)
    {
        using var db = factory.Create();

        var createTablesSql = @"
            CREATE TABLE IF NOT EXISTS Groups (
                Id SERIAL PRIMARY KEY,
                Name TEXT NOT NULL,
                Version INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS Users (
                Id SERIAL PRIMARY KEY,
                Login TEXT NOT NULL,
                Password TEXT NOT NULL,
                FullName TEXT NOT NULL,
                Role TEXT NOT NULL,
                GroupId INTEGER,
                Version INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (GroupId) REFERENCES Groups(Id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS Sessions (
                Token TEXT PRIMARY KEY,
                UserId INTEGER NOT NULL,
                FOREIGN KEY (UserId) REFERENCES Users(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS Courses (
                Id SERIAL PRIMARY KEY,
                Name TEXT NOT NULL,
                TeacherId INTEGER,
                GradingPolicy TEXT,
                Archived INTEGER NOT NULL DEFAULT 0,
                Version INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (TeacherId) REFERENCES Users(Id) ON DELETE SET NULL
            );

            CREATE TABLE IF NOT EXISTS CourseGroups (
                CourseId INTEGER NOT NULL,
                GroupId INTEGER NOT NULL,
                PRIMARY KEY (CourseId, GroupId),
                FOREIGN KEY (CourseId) REFERENCES Courses(Id) ON DELETE CASCADE,
                FOREIGN KEY (GroupId) REFERENCES Groups(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS Assignments (
                Id SERIAL PRIMARY KEY,
                Title TEXT NOT NULL,
                Deadline TIMESTAMP,
                Type TEXT NOT NULL DEFAULT 'Домашняя работа',
                Status TEXT NOT NULL DEFAULT 'Архив',
                CourseId INTEGER NOT NULL,
                MachineConfigJson TEXT,
                Version INTEGER NOT NULL DEFAULT 1,
                ConfigVersion INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (CourseId) REFERENCES Courses(Id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS Submissions (
                Id SERIAL PRIMARY KEY,
                AssignmentId INTEGER NOT NULL,
                StudentId INTEGER NOT NULL,
                SolutionJson TEXT NOT NULL,
                SubmittedAt TIMESTAMP NOT NULL,
                Grade INTEGER,
                TeacherComment TEXT,
                Status TEXT NOT NULL DEFAULT 'Не оценено',
                Version INTEGER NOT NULL DEFAULT 1,
                AssignmentConfigVersion INTEGER NOT NULL DEFAULT 1,
                FOREIGN KEY (AssignmentId) REFERENCES Assignments(Id) ON DELETE CASCADE,
                FOREIGN KEY (StudentId) REFERENCES Users(Id) ON DELETE CASCADE
            );
        ";

        db.Execute(createTablesSql);
        db.Execute(SchemaMigrationSql);

        SeedData(db);
    }

    private const string SchemaMigrationSql = @"
        DO $$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='groups' AND column_name='version') THEN
                ALTER TABLE Groups ADD COLUMN Version INTEGER NOT NULL DEFAULT 1;
            END IF;

            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='users' AND column_name='version') THEN
                ALTER TABLE Users ADD COLUMN Version INTEGER NOT NULL DEFAULT 1;
            END IF;

            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='courses' AND column_name='gradingpolicy') THEN
                ALTER TABLE Courses ADD COLUMN GradingPolicy TEXT;
            END IF;
            UPDATE Courses
            SET GradingPolicy = '{""Домашняя работа"":1.0,""Лабораторная работа"":1.0,""Самостоятельная работа"":1.0,""Контрольная работа"":1.0,""Экзамен"":1.0}'
            WHERE TRIM(COALESCE(GradingPolicy, '')) = '';
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='courses' AND column_name='archived') THEN
                ALTER TABLE Courses ADD COLUMN Archived INTEGER NOT NULL DEFAULT 0;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='courses' AND column_name='version') THEN
                ALTER TABLE Courses ADD COLUMN Version INTEGER NOT NULL DEFAULT 1;
            END IF;

            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='description')
               AND NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='machineconfigjson') THEN
                ALTER TABLE Assignments RENAME COLUMN Description TO MachineConfigJson;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='machineconfigjson') THEN
                ALTER TABLE Assignments ADD COLUMN MachineConfigJson TEXT;
            END IF;
            IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='description')
               AND EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='machineconfigjson') THEN
                UPDATE Assignments
                   SET MachineConfigJson = Description
                 WHERE MachineConfigJson IS NULL AND Description IS NOT NULL;
                ALTER TABLE Assignments DROP COLUMN Description;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='version') THEN
                ALTER TABLE Assignments ADD COLUMN Version INTEGER NOT NULL DEFAULT 1;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='assignments' AND column_name='configversion') THEN
                ALTER TABLE Assignments ADD COLUMN ConfigVersion INTEGER NOT NULL DEFAULT 1;
            END IF;

            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='submissions' AND column_name='version') THEN
                ALTER TABLE Submissions ADD COLUMN Version INTEGER NOT NULL DEFAULT 1;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name='submissions' AND column_name='assignmentconfigversion') THEN
                ALTER TABLE Submissions ADD COLUMN AssignmentConfigVersion INTEGER NOT NULL DEFAULT 1;
            END IF;
        END $$;

        UPDATE Users SET Role = 'Admin'
            WHERE Login = 'admin' AND Role <> 'Admin';

        UPDATE Users SET Role = 'Student'
            WHERE Role NOT IN ('Student', 'Teacher', 'Admin');

        UPDATE Assignments SET Status = 'Архив'
            WHERE Status IN ('Черновик', 'Скрыто', 'Закрыто', '', ' ')
               OR Status NOT IN ('Опубликовано', 'Архив');

        UPDATE Assignments SET Type = 'Домашняя работа'
            WHERE Type IS NULL OR TRIM(Type) = '';

        UPDATE Submissions SET Status = 'Не сдано'
            WHERE Status = 'Черновик';

        UPDATE Submissions SET Status = 'Не оценено'
            WHERE Status NOT IN ('Не сдано', 'Не оценено', 'Оценено');

        DELETE FROM Sessions s USING Sessions s2
            WHERE s.UserId = s2.UserId
              AND s.Token < s2.Token;

        DELETE FROM Submissions s USING Submissions s2
            WHERE s.AssignmentId = s2.AssignmentId
              AND s.StudentId = s2.StudentId
              AND s.Id < s2.Id;

        ALTER TABLE Groups DROP COLUMN IF EXISTS CreatedAt;
        ALTER TABLE Groups DROP COLUMN IF EXISTS UpdatedAt;

        ALTER TABLE Users DROP COLUMN IF EXISTS LastLoginAt;
        ALTER TABLE Users DROP COLUMN IF EXISTS MustChangePassword;
        ALTER TABLE Users DROP COLUMN IF EXISTS CreatedAt;
        ALTER TABLE Users DROP COLUMN IF EXISTS UpdatedAt;

        ALTER TABLE Sessions DROP COLUMN IF EXISTS CreatedAt;
        ALTER TABLE Sessions DROP COLUMN IF EXISTS LastActivityAt;
        ALTER TABLE Sessions DROP COLUMN IF EXISTS IpAddress;

        ALTER TABLE Courses DROP COLUMN IF EXISTS Description;
        ALTER TABLE Courses DROP COLUMN IF EXISTS CreatedAt;
        ALTER TABLE Courses DROP COLUMN IF EXISTS UpdatedAt;

        ALTER TABLE Assignments DROP COLUMN IF EXISTS Description;
        ALTER TABLE Assignments DROP COLUMN IF EXISTS IsLocked;
        ALTER TABLE Assignments DROP COLUMN IF EXISTS CreatedAt;
        ALTER TABLE Assignments DROP COLUMN IF EXISTS UpdatedAt;

        ALTER TABLE Submissions DROP COLUMN IF EXISTS IsBeingChecked;
        ALTER TABLE Submissions DROP COLUMN IF EXISTS CheckStartedAt;
        ALTER TABLE Submissions DROP COLUMN IF EXISTS IsOutdated;
        ALTER TABLE Submissions DROP COLUMN IF EXISTS CreatedAt;
        ALTER TABLE Submissions DROP COLUMN IF EXISTS UpdatedAt;

        DROP TABLE IF EXISTS LoginAttempts;
        DROP TABLE IF EXISTS SessionTerminationReasons;
        DROP TABLE IF EXISTS CourseEnrollments;
        DROP TABLE IF EXISTS PerformanceRecords;
        DROP TABLE IF EXISTS StudentTaskRecords;

        ALTER TABLE Assignments ALTER COLUMN Type SET DEFAULT 'Домашняя работа';
        ALTER TABLE Assignments ALTER COLUMN Status SET DEFAULT 'Архив';
        ALTER TABLE Submissions ALTER COLUMN Status SET DEFAULT 'Не оценено';

        CREATE UNIQUE INDEX IF NOT EXISTS ux_groups_name_ci ON Groups (LOWER(Name));
        CREATE UNIQUE INDEX IF NOT EXISTS ux_users_login_ci ON Users (LOWER(Login));
        CREATE UNIQUE INDEX IF NOT EXISTS ux_sessions_userid ON Sessions(UserId);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_courses_name_ci ON Courses (LOWER(Name));
        CREATE UNIQUE INDEX IF NOT EXISTS ux_assignments_course_title_ci ON Assignments (CourseId, LOWER(Title));
        CREATE UNIQUE INDEX IF NOT EXISTS ux_submissions_assignment_student ON Submissions(AssignmentId, StudentId);

        CREATE INDEX IF NOT EXISTS idx_users_groupid ON Users(GroupId);
        CREATE INDEX IF NOT EXISTS idx_users_role ON Users(Role);
        CREATE INDEX IF NOT EXISTS idx_courses_teacherid ON Courses(TeacherId);
        CREATE INDEX IF NOT EXISTS idx_courses_archived ON Courses(Archived);
        CREATE INDEX IF NOT EXISTS idx_coursegroups_groupid ON CourseGroups(GroupId);
        CREATE INDEX IF NOT EXISTS idx_assignments_courseid ON Assignments(CourseId);
        CREATE INDEX IF NOT EXISTS idx_assignments_status ON Assignments(Status);
        CREATE INDEX IF NOT EXISTS idx_assignments_deadline ON Assignments(Deadline);
        CREATE INDEX IF NOT EXISTS idx_submissions_assignmentid ON Submissions(AssignmentId);
        CREATE INDEX IF NOT EXISTS idx_submissions_studentid ON Submissions(StudentId);
        CREATE INDEX IF NOT EXISTS idx_submissions_status ON Submissions(Status);

        DO $$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'chk_users_role') THEN
                ALTER TABLE Users ADD CONSTRAINT chk_users_role
                    CHECK (Role IN ('Student', 'Teacher', 'Admin'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'chk_courses_archived') THEN
                ALTER TABLE Courses ADD CONSTRAINT chk_courses_archived
                    CHECK (Archived IN (0, 1));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'chk_assignments_status') THEN
                ALTER TABLE Assignments ADD CONSTRAINT chk_assignments_status
                    CHECK (Status IN ('Опубликовано', 'Архив'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'chk_submissions_status') THEN
                ALTER TABLE Submissions ADD CONSTRAINT chk_submissions_status
                    CHECK (Status IN ('Не сдано', 'Не оценено', 'Оценено'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'chk_submissions_grade') THEN
                ALTER TABLE Submissions ADD CONSTRAINT chk_submissions_grade
                    CHECK (Grade IS NULL OR (Grade >= 0 AND Grade <= 100));
            END IF;
        END $$;
    ";

    private static void SeedData(System.Data.IDbConnection db)
    {
        var teacherCount = db.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM Users WHERE Role IN ('Teacher', 'Admin')");

        if (teacherCount == 0)
        {
            var adminHash = BCrypt.Net.BCrypt.HashPassword("Admin123");
            db.Execute(
                "INSERT INTO Users (Login, Password, FullName, Role) " +
                "VALUES ('admin', @Hash, 'Администратор', 'Admin')",
                new { Hash = adminHash });

            var teacherHash = BCrypt.Net.BCrypt.HashPassword("Teacher123");
            db.Execute(
                "INSERT INTO Users (Login, Password, FullName, Role) " +
                "VALUES ('teacher', @Hash, 'Преподаватель Тестовый', 'Teacher')",
                new { Hash = teacherHash });
        }

        var studentCount = db.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM Users WHERE Role = 'Student'");
        if (studentCount > 0) return;

        var groupId = db.ExecuteScalar<int>(
            "INSERT INTO Groups (Name) VALUES ('РИС-24-1') RETURNING Id");

        (string LastName, string FirstName, string MiddleName)[] students =
        {
            ("Иванов", "Иван", "Иванович"),
            ("Петров", "Петр", "Петрович"),
            ("Сидоров", "Сидор", "Сидорович")
        };

        var studentHash = BCrypt.Net.BCrypt.HashPassword("Stud123");
        for (int i = 0; i < students.Length; i++)
        {
            var s = students[i];
            db.Execute(
                "INSERT INTO Users (Login, Password, FullName, Role, GroupId) " +
                "VALUES (@Login, @Hash, @FullName, 'Student', @GroupId)",
                new
                {
                    Login = $"st{i + 1}",
                    Hash = studentHash,
                    FullName = $"{s.LastName} {s.FirstName} {s.MiddleName}",
                    GroupId = groupId
                });
        }
    }
}
