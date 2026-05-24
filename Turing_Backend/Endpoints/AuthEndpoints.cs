using Dapper;
using Turing_Backend.Common;
using Turing_Backend.Database;
using Turing_Backend.Dtos;
using Turing_Backend.Hubs;
using Turing_Backend.Models;
using Turing_Backend.Services;

namespace Turing_Backend.Endpoints;

public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/Auth/login", async (LoginRequest loginData, HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            using var db = dbFactory.Create();

            var user = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Login = @Login",
                new { loginData.Login });

            bool ok = user != null && BCrypt.Net.BCrypt.Verify(loginData.Password, user.Password);

            if (!ok)
            {
                return Results.Json(new
                {
                    Reason = "InvalidCredentials",
                    Message = "Неверный логин или пароль. Проверьте правильность ввода и повторите попытку."
                }, statusCode: 401);
            }

            var existingSession = await db.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT Token FROM Sessions WHERE UserId = @UserId LIMIT 1",
                new { UserId = user!.Id });

            if (existingSession != null)
            {
                return Results.Json(new
                {
                    Reason = "AlreadyLoggedIn",
                    Message = $"В учётную запись «{user.Login}» уже выполнен вход с другого устройства.\n\n" +
                              "Одновременная работа в одной учётной записи с разных устройств запрещена. " +
                              "Дождитесь, пока работа на другом устройстве будет завершена, либо обратитесь к администратору."
                }, statusCode: 409);
            }

            string groupName = "";
            if (user.GroupId.HasValue)
            {
                groupName = await db.ExecuteScalarAsync<string>(
                    "SELECT Name FROM Groups WHERE Id = @Id",
                    new { Id = user.GroupId }) ?? "";
            }

            var sessionToken = Guid.NewGuid().ToString("N");
            await db.ExecuteAsync(
                "INSERT INTO Sessions (Token, UserId) VALUES (@Token, @UserId)",
                new { Token = sessionToken, UserId = user.Id });

            return Results.Ok(new
            {
                Id = user.Id,
                SessionId = sessionToken,
                Role = user.Role,
                FullName = user.FullName,
                Login = user.Login,
                Group = groupName
            });
        });

        app.MapPost("/api/Auth/logout", async (HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            if (!ctx.Request.Headers.TryGetValue("X-Session-Id", out var token))
                return Results.Ok();

            using var db = dbFactory.Create();
            string tokenStr = token.ToString();
            await db.ExecuteAsync("DELETE FROM Sessions WHERE Token = @Token", new { Token = tokenStr });
            NotificationHub.RemoveSession(tokenStr);
            return Results.Ok();
        });

        app.MapGet("/api/Auth/me", async (HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            int userId = (int)ctx.Items["UserId"]!;
            using var db = dbFactory.Create();

            var user = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Id = @Id", new { Id = userId });

            if (user == null)
            {
                return Common.ApiResults.SessionEnded("UserDeleted",
                    "Ваша учётная запись была удалена администратором. Сохраните свою работу через «Файл → Экспорт программы», после чего войдите заново.");
            }

            string groupName = "";
            if (user.GroupId.HasValue)
            {
                groupName = await db.ExecuteScalarAsync<string>(
                    "SELECT Name FROM Groups WHERE Id = @Id",
                    new { Id = user.GroupId }) ?? "";
            }

            return Results.Ok(new
            {
                Id = user.Id,
                Login = user.Login,
                FullName = user.FullName,
                Role = user.Role,
                Group = groupName
            });
        });

        app.MapPost("/api/Auth/change-password", async (ChangePasswordDto dto, HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            int userId = (int)ctx.Items["UserId"]!;
            using var db = dbFactory.Create();

            var user = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Id = @Id", new { Id = userId });
            if (user == null) return Results.NotFound();

            if (!BCrypt.Net.BCrypt.Verify(dto.OldPassword, user.Password))
                return Results.BadRequest(new { Error = "Текущий пароль введён неверно. Проверьте правильность ввода." });

            var (pwOk, pwErr) = ValidationRules.ValidatePassword(dto.NewPassword);
            if (!pwOk)
                return Results.BadRequest(new { Error = pwErr });

            if (dto.OldPassword == dto.NewPassword)
                return Results.BadRequest(new { Error = "Новый пароль должен отличаться от текущего." });

            var newHash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword);
            await db.ExecuteAsync(
                "UPDATE Users SET Password = @Hash, Version = Version + 1 WHERE Id = @Id",
                new { Hash = newHash, Id = userId });

            return Results.Ok();
        });

        // Собственный профиль через это окно может менять только администратор.
        // Студенты и преподаватели по-прежнему редактируются администратором.
        app.MapPut("/api/Auth/profile", async (UpdateProfileDto dto, HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            string role = (string)ctx.Items["Role"]!;
            if (role != "Admin")
            {
                return Results.Json(new
                {
                    Error = "Изменение ФИО доступно только администратору. Обратитесь к администратору для корректировки персональных данных."
                }, statusCode: 403);
            }

            var (nameOk, nameErr) = ValidationRules.ValidateFullName(dto.FullName);
            if (!nameOk)
                return Results.BadRequest(new { Error = nameErr });

            var (lgOk, lgErr) = ValidationRules.ValidateLogin(dto.Login);
            if (!lgOk)
                return Results.BadRequest(new { Error = lgErr });

            int userId = (int)ctx.Items["UserId"]!;
            using var db = dbFactory.Create();

            var user = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Id = @Id AND Role = 'Admin'",
                new { Id = userId });
            if (user == null)
            {
                return Common.ApiResults.SessionEnded("UserDeleted",
                    "Ваша учётная запись была удалена. Сохраните работу и войдите заново.");
            }

            string trimmedLogin = dto.Login.Trim();
            string normalizedName = ValidationRules.NormalizeFullName(dto.FullName);

            if (!string.Equals(user.Login, trimmedLogin, StringComparison.OrdinalIgnoreCase))
            {
                var conflict = await db.QueryFirstOrDefaultAsync<User>(
                    "SELECT * FROM Users WHERE LOWER(Login) = LOWER(@Login) AND Id <> @Id",
                    new { Login = trimmedLogin, Id = userId });
                if (conflict != null)
                    return Common.ApiResults.Conflict("DuplicateName",
                        $"Логин «{trimmedLogin}» уже занят другим пользователем. Выберите другой логин.");
            }

            try
            {
                await db.ExecuteAsync(
                    "UPDATE Users SET Login = @Login, FullName = @FullName, Version = Version + 1 WHERE Id = @Id",
                    new { Login = trimmedLogin, FullName = normalizedName, Id = userId });
            }
            catch (Exception ex) when (PostgresErrorHelper.IsUniqueViolation(ex))
            {
                return Common.ApiResults.Conflict("DuplicateName",
                    $"Логин «{trimmedLogin}» уже занят другим пользователем. Выберите другой логин.");
            }

            return Results.Ok(new { Login = trimmedLogin, FullName = normalizedName });
        });

        // Полный метод POST /api/Admin/teachers — создание преподавателя.
        // Изменение: добавлен NotificationService notify в DI; возвращаем созданный Id;
        // после успешного INSERT шлём BroadcastDataChangedAsync, чтобы открытые окна
        // "Администрирование" → вкладка "Преподаватели" обновились автоматически у всех
        // админов, как если бы они нажали "🔄 Обновить".
        app.MapPost("/api/Admin/teachers", async (CreateTeacherDto dto, HttpContext ctx, DbConnectionFactory dbFactory, NotificationService notify) =>
        {
            if ((string)ctx.Items["Role"]! != "Admin") return Results.Forbid();

            var (nameOk, nameErr) = ValidationRules.ValidateFullName(dto.FullName);
            if (!nameOk)
                return Results.BadRequest(new { Error = nameErr });

            var (lgOk, lgErr) = ValidationRules.ValidateLogin(dto.Login);
            if (!lgOk)
                return Results.BadRequest(new { Error = lgErr });

            var (pwOk, pwErr) = ValidationRules.ValidatePassword(dto.Password);
            if (!pwOk)
                return Results.BadRequest(new { Error = pwErr });

            using var db = dbFactory.Create();
            string trimmedLogin = dto.Login.Trim();
            // Проверка дубликата логина: возвращаем 409 с Reason="DuplicateName",
            // чтобы клиент показал конкретное сообщение о занятом логине, а не общее
            // окно «данные устарели».
            var existing = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE LOWER(Login) = LOWER(@Login)", new { Login = trimmedLogin });
            if (existing != null)
                return Common.ApiResults.Conflict("DuplicateName",
                    $"Логин «{trimmedLogin}» уже занят другим пользователем. Выберите другой логин.");

            var hash = BCrypt.Net.BCrypt.HashPassword(dto.Password);
            int newId;
            try
            {
                newId = await db.ExecuteScalarAsync<int>(
                    "INSERT INTO Users (Login, Password, FullName, Role) VALUES (@Login, @Hash, @Name, 'Teacher') RETURNING Id",
                    new { Login = trimmedLogin, Hash = hash, Name = ValidationRules.NormalizeFullName(dto.FullName) });
            }
            catch (Exception ex) when (PostgresErrorHelper.IsUniqueViolation(ex))
            {
                return Common.ApiResults.Conflict("DuplicateName",
                    $"Логин «{trimmedLogin}» уже занят другим пользователем. Выберите другой логин.");
            }

            // Push-обновление: вкладка "Преподаватели" в окне "Администрирование",
            // фильтр преподавателей в окне "Курсы" — должны автоматически пополниться
            // у всех админов в системе, без нажатия кнопки "🔄 Обновить".
            await notify.BroadcastDataChangedAsync("Teacher", "Created", newId);
            return Results.Ok(new { Id = newId });
        });



        app.MapGet("/api/Admin/teachers", async (HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            if ((string)ctx.Items["Role"]! != "Admin") return Results.Forbid();
            using var db = dbFactory.Create();
            var teachers = await db.QueryAsync<User>(
                "SELECT Id, Login, FullName, Role, NULL::timestamp as LastLoginAt, Version FROM Users WHERE Role = 'Teacher' ORDER BY FullName");
            return Results.Ok(teachers);
        });

        // Полный метод DELETE /api/Admin/teachers/{id} — удаление преподавателя.
        // Изменение: после успешного DELETE шлём BroadcastDataChangedAsync("Teacher","Deleted",id),
        // чтобы вкладка "Преподаватели" у всех админов обновилась мгновенно. Кроме того,
        // удаление преподавателя обнуляет TeacherId в его курсах — поэтому также шлём
        // "Course","Updated" для каждого затронутого курса (или общий broadcast).
        app.MapDelete("/api/Admin/teachers/{id:int}", async (int id, HttpContext ctx, DbConnectionFactory dbFactory, NotificationService notify) =>
        {
            if ((string)ctx.Items["Role"]! != "Admin") return Results.Forbid();
            int currentUserId = (int)ctx.Items["UserId"]!;
            if (currentUserId == id)
                return Results.BadRequest(new { Error = "Нельзя удалить собственную учётную запись." });

            using var db = dbFactory.Create();

            var target = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Id = @Id AND Role = 'Teacher'",
                new { Id = id });
            if (target == null)
                return Common.ApiResults.Gone("UserDeleted",
                    "Преподаватель уже был удалён другим администратором.");

            await notify.EndAllSessionsForUserAsync(id, "AccountDeleted",
                $"Ваша учётная запись «{target.Login}» была удалена администратором. " +
                "Войти в систему больше нельзя.");

            await db.ExecuteAsync("DELETE FROM Users WHERE Id = @Id AND Role = 'Teacher'", new { Id = id });

            // Push-обновление: вкладки "Преподаватели" и "Курсы" у всех админов обновятся
            // автоматически — список преподавателей сократится, у курсов исчезнет ФИО автора.
            await notify.BroadcastDataChangedAsync("Teacher", "Deleted", id);
            await notify.BroadcastDataChangedAsync("Course", "Updated", 0);
            return Results.Ok();
        });


        // Полный метод PUT /api/Admin/teachers/{id} — изменение преподавателя.
        // Изменение: после успешного UPDATE шлём BroadcastDataChangedAsync("Teacher","Updated",id),
        // чтобы у всех админов вкладка "Преподаватели" и фильтры по преподавателю в "Курсах"
        // обновились автоматически (новое ФИО / новый логин).
        app.MapPut("/api/Admin/teachers/{id:int}", async (int id, UpdateTeacherDto dto, HttpContext ctx, DbConnectionFactory dbFactory, NotificationService notify) =>
        {
            if ((string)ctx.Items["Role"]! != "Admin") return Results.Forbid();

            var (nameOk, nameErr) = ValidationRules.ValidateFullName(dto.FullName);
            if (!nameOk)
                return Results.BadRequest(new { Error = nameErr });

            var (lgOk, lgErr) = ValidationRules.ValidateLogin(dto.Login);
            if (!lgOk)
                return Results.BadRequest(new { Error = lgErr });

            using var db = dbFactory.Create();

            var target = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Id = @Id AND Role = 'Teacher'",
                new { Id = id });
            if (target == null) return Common.ApiResults.Gone("UserDeleted",
                "Преподаватель был удалён другим администратором. Список будет обновлён.");

            string trimmedLogin = dto.Login.Trim();
            string normalizedName = ValidationRules.NormalizeFullName(dto.FullName);

            if (!string.Equals(target.Login, trimmedLogin, StringComparison.OrdinalIgnoreCase))
            {
                // Проверка дубликата логина: разрешаем оставить прежний логин,
                // но не разрешаем занять чужой. На дубликат — 409 с DuplicateName.
                var conflict = await db.QueryFirstOrDefaultAsync<User>(
                    "SELECT * FROM Users WHERE LOWER(Login) = LOWER(@Login) AND Id <> @Id",
                    new { Login = trimmedLogin, Id = id });
                if (conflict != null)
                    return Common.ApiResults.Conflict("DuplicateName",
                        $"Логин «{trimmedLogin}» уже занят другим пользователем. Выберите другой логин.");
            }

            bool loginChanged = !string.Equals(target.Login, trimmedLogin, StringComparison.Ordinal);
            bool nameChanged = !string.Equals(target.FullName, normalizedName, StringComparison.Ordinal);

            try
            {
                await db.ExecuteAsync(
                    "UPDATE Users SET Login = @Login, FullName = @Name, Version = Version + 1 WHERE Id = @Id",
                    new { Login = trimmedLogin, Name = normalizedName, Id = id });
            }
            catch (Exception ex) when (PostgresErrorHelper.IsUniqueViolation(ex))
            {
                return Common.ApiResults.Conflict("DuplicateName",
                    $"Логин «{trimmedLogin}» уже занят другим пользователем. Выберите другой логин.");
            }

            if (loginChanged)
            {
                await notify.EndAllSessionsForUserAsync(id, "LoginChanged",
                    "Администратор изменил ваш логин. Текущая сессия завершена. Войдите в систему, используя новый логин.");
            }

            // Push-обновление таблиц "Преподаватели" и фильтра преподавателей в "Курсах"
            // у всех админов автоматически — без нажатия "🔄 Обновить".
            else if (nameChanged)
            {
                await notify.NotifyProfileChangedAsync(id, normalizedName, trimmedLogin, null, "NameChanged");
            }

            await notify.BroadcastDataChangedAsync("Teacher", "Updated", id);
            return Results.Ok(new { LoginChanged = loginChanged });
        });



        // Полный метод POST /api/Admin/reset-password/{userId} — сброс пароля админом/преподом.
        // После успешного UPDATE завершаем активную сессию и обновляем таблицы пользователей.
        app.MapPost("/api/Admin/reset-password/{userId:int}", async (int userId, ResetPasswordDto dto, HttpContext ctx, DbConnectionFactory dbFactory, NotificationService notify) =>
        {
            string role = (string)ctx.Items["Role"]!;
            if (role != "Admin" && role != "Teacher") return Results.Forbid();

            int currentUserId = (int)ctx.Items["UserId"]!;
            if (currentUserId == userId)
                return Results.BadRequest(new { Error = "Нельзя сбросить собственный пароль через окно администрирования. Используйте «Сменить пароль» в профиле." });

            var (pwOk, pwErr) = ValidationRules.ValidatePassword(dto.NewPassword);
            if (!pwOk)
                return Results.BadRequest(new { Error = pwErr });

            using var db = dbFactory.Create();
            var target = await db.QueryFirstOrDefaultAsync<User>(
                "SELECT * FROM Users WHERE Id = @Id", new { Id = userId });
            if (target == null) return Common.ApiResults.Gone("UserDeleted",
                "Пользователь был удалён другим администратором. Список будет обновлён.");

            if (role == "Teacher" && target.Role != "Student") return Results.Forbid();

            if (BCrypt.Net.BCrypt.Verify(dto.NewPassword, target.Password))
                return Results.BadRequest(new { Error = "Новый пароль должен отличаться от текущего пароля пользователя." });

            var hash = BCrypt.Net.BCrypt.HashPassword(dto.NewPassword);
            await db.ExecuteAsync(
                "UPDATE Users SET Password = @Hash, Version = Version + 1 WHERE Id = @Id",
                new { Hash = hash, Id = userId });

            await notify.EndAllSessionsForUserAsync(userId, "PasswordReset",
                "Администратор изменил пароль для вашей учётной записи. Текущая сессия завершена. Войдите заново с новым паролем.");

            // Push-обновление: таблицы "Студенты" / "Преподаватели" обновятся у всех клиентов.
            string entity = target.Role == "Teacher" ? "Teacher" : "Student";
            await notify.BroadcastDataChangedAsync(entity, "Updated", userId);

            return Results.Ok();
        });


        app.MapGet("/api/Admin/user-session-status/{userId:int}", async (int userId, HttpContext ctx, DbConnectionFactory dbFactory) =>
        {
            string role = (string)ctx.Items["Role"]!;
            if (role != "Admin" && role != "Teacher") return Results.Forbid();

            using var db = dbFactory.Create();
            var session = await db.QueryFirstOrDefaultAsync<dynamic>(
                "SELECT Token FROM Sessions WHERE UserId = @UserId",
                new { UserId = userId });

            if (session == null)
                return Results.Ok(new { IsOnline = false });

            return Results.Ok(new
            {
                IsOnline = true,
                LastActivityAt = DateTime.Now,
                IpAddress = ""
            });
        });
    }
}
