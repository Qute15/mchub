using System.Net;
using Microsoft.EntityFrameworkCore;
using MChub.Server.Auth;
using MChub.Server.Data;
using MChub.Server.Services;

namespace MChub.Server.Endpoints;

/// <summary>v8.0 P0：合规与社交基础（规则/隐私、处罚记录、UID 昵称、在线状态、注销、用户查找；管理端处罚/IP 封禁/官方邮件/站内提醒）。</summary>
public static class ComplianceEndpoints
{
    private const long EvidenceMaxBytes = 2 * 1024 * 1024;
    private static readonly string[] OnlineStatuses = ["", "single", "multi", "lan", "minigame"];
    private static readonly string[] ReservedNicknames = ["MD3官方", "MD3", "管理员", "admin", "administrator", "系统", "官方"];

    public static void MapComplianceEndpoints(this WebApplication app)
    {
        MapLegal(app);
        MapMe(app);
        MapUsers(app);
        MapAdmin(app);
    }

    // ------------------------------------------------------------------ 公共：规则与隐私

    private static void MapLegal(WebApplication app)
    {
        app.MapGet("/api/legal", () => Results.Ok(new
        {
            version = LegalContent.Version,
            rulesTitle = LegalContent.RulesTitle,
            privacyTitle = LegalContent.PrivacyTitle,
            rules = LegalContent.Rules,
            privacy = LegalContent.Privacy,
        }));
    }

    // ------------------------------------------------------------------ 当前用户

    private static void MapMe(WebApplication app)
    {
        app.MapPost("/api/me/rules/accept", async (HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == me);
            if (user is null || AccountState.IsDeleted(user))
            {
                return Results.Unauthorized();
            }

            var now = DateTimeOffset.UtcNow;
            user.RulesAcceptedVersion = LegalContent.Version;
            user.RulesAcceptedAt = now;
            user.LastIp = context.GetClientIp();
            user.LastSeenAt = now;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, version = LegalContent.Version, acceptedAt = user.RulesAcceptedAt });
        });

        app.MapGet("/api/me/punishments", async (HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == me);
            if (user is null || AccountState.IsDeleted(user))
            {
                return Results.Unauthorized();
            }

            var now = DateTimeOffset.UtcNow;
            var rows = (await db.Punishments.AsNoTracking().Where(p => p.UserId == me).ToListAsync())
                .OrderByDescending(p => p.CreatedAt)
                .ToList();
            var active = rows.Where(p => p.RevokedAt is null && (p.ExpiresAt is null || p.ExpiresAt > now)).ToList();
            return Results.Ok(new
            {
                items = rows.Select(p => new
                {
                    id = p.Id,
                    level = p.Level,
                    levelTitle = Compliance.LevelTitle(p.Level),
                    reason = p.Reason,
                    evidenceText = p.EvidenceText,
                    evidenceUrl = p.EvidenceUrl,
                    source = p.Source,
                    sourceLabel = SourceLabel(p.Source),
                    createdAt = p.CreatedAt,
                    expiresAt = p.ExpiresAt,
                    revokedAt = p.RevokedAt,
                    revoked = p.RevokedAt is not null,
                    active = p.RevokedAt is null && (p.ExpiresAt is null || p.ExpiresAt > now),
                }).ToList(),
                counts = new
                {
                    a = rows.Count(p => p.RevokedAt is null && p.Level == "A"),
                    b = rows.Count(p => p.RevokedAt is null && p.Level == "B"),
                    c = rows.Count(p => p.RevokedAt is null && p.Level == "C"),
                    d = rows.Count(p => p.RevokedAt is null && p.Level == "D"),
                },
                state = new
                {
                    isBanned = AccountState.IsBannedActive(user, now),
                    bannedUntil = user.BannedUntil,
                    banReason = user.BanReason,
                    onlineRestricted = user.OnlineRestricted && !AccountState.IsBannedActive(user, now),
                    onlineRestrictedUntil = user.OnlineRestrictedAt,
                    onlineRestrictedReason = user.OnlineRestrictedReason,
                    isMuted = AccountState.IsMutedActive(user, now),
                    mutedUntil = user.MutedUntil,
                    muteReason = user.MuteReason,
                    rulesAcceptedVersion = user.RulesAcceptedVersion,
                    rulesAcceptedAt = user.RulesAcceptedAt,
                    rulesCurrentVersion = LegalContent.Version,
                },
            });
        });

        app.MapPost("/api/me/nickname", async (NicknameChangeRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == me);
            if (user is null || AccountState.IsDeleted(user))
            {
                return Results.Unauthorized();
            }

            var nick = (request.Nickname ?? string.Empty).Trim();
            var error = ValidateNickname(nick);
            if (error is not null)
            {
                return Results.BadRequest(new { error });
            }

            if (ReservedNicknames.Any(r => string.Equals(r, nick, StringComparison.OrdinalIgnoreCase)))
            {
                return Results.BadRequest(new { error = "该昵称不可使用，请换一个。" });
            }

            var now = DateTimeOffset.UtcNow;
            if (user.NicknameChangedAt is { } last)
            {
                var next = last.AddDays(30);
                if (now < next)
                {
                    var days = Math.Max(1, (int)Math.Ceiling((next - now).TotalDays));
                    return Results.Json(
                        new { error = $"昵称 30 天内只能修改一次，还需等待约 {days} 天。", nextChangeAt = next },
                        statusCode: 429);
                }
            }

            var others = await db.Users.AsNoTracking()
                .Where(u => u.Id != me)
                .Select(u => new { u.Nickname, u.Username, u.DeletedAt })
                .ToListAsync();
            var taken = others.Any(o =>
                string.Equals(o.Nickname, nick, StringComparison.OrdinalIgnoreCase)
                || (o.DeletedAt == null && string.Equals(o.Username, nick, StringComparison.OrdinalIgnoreCase)));
            if (taken)
            {
                return Results.Conflict(new { error = "该昵称已被占用（昵称与用户名全局唯一，不区分大小写）。" });
            }

            user.Nickname = nick;
            user.NicknameChangedAt = now;
            user.LastSeenAt = now;
            await db.SaveChangesAsync();
            return Results.Ok(new
            {
                ok = true,
                nickname = nick,
                uid = user.Uid,
                nextChangeAt = now.AddDays(30),
            });
        });

        app.MapPost("/api/me/online-status", async (OnlineStatusUpdateRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == me);
            if (user is null || AccountState.IsDeleted(user))
            {
                return Results.Unauthorized();
            }

            var status = (request.Status ?? string.Empty).Trim().ToLowerInvariant();
            if (!OnlineStatuses.Contains(status))
            {
                return Results.BadRequest(new { error = "在线状态无效。" });
            }

            var now = DateTimeOffset.UtcNow;
            user.OnlineStatus = status.Length == 0 ? null : status;
            user.OnlineStatusAt = now;
            user.LastSeenAt = now;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, status });
        });

        app.MapPost("/api/me/delete", async (
            AccountDeleteRequest request,
            HttpContext context,
            AppDbContext db,
            PasswordHasher hasher) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == me);
            if (user is null || AccountState.IsDeleted(user))
            {
                return Results.Unauthorized();
            }

            if (string.IsNullOrEmpty(request.Password) || !hasher.Verify(request.Password, user.PasswordHash, user.PasswordSalt))
            {
                return Results.BadRequest(new { error = "密码不正确。" });
            }

            var mode = (request.Mode ?? string.Empty).Trim().ToLowerInvariant();
            if (mode != "clear" && mode != "permanent")
            {
                return Results.BadRequest(new { error = "注销方式无效。" });
            }

            await AccountDeletion.DeleteAsync(db, user, mode, context.GetClientIp(), DateTimeOffset.UtcNow);
            return Results.Ok(new { ok = true, mode });
        });
    }

    // ------------------------------------------------------------------ 用户查找

    private static void MapUsers(WebApplication app)
    {
        app.MapGet("/api/users/find", async (string? q, AppDbContext db) =>
        {
            var query = (q ?? string.Empty).Trim();
            if (query.Length == 0)
            {
                return Results.Ok(new { items = Array.Empty<UserSearchDto>() });
            }

            var all = (await db.Users.AsNoTracking()
                    .Where(u => u.DeletedAt == null && !u.IsSystem)
                    .ToListAsync())
                .ToList();

            int? uidQuery = int.TryParse(query, out var n) && n > 0 ? n : null;
            var matched = all.Where(u =>
                    (uidQuery is not null && u.Uid == uidQuery)
                    || u.Username.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || u.Nickname.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(u => uidQuery is not null && u.Uid == uidQuery)
                .ThenByDescending(u => string.Equals(u.Nickname, query, StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(u.Username, query, StringComparison.OrdinalIgnoreCase))
                .ThenBy(u => u.Uid)
                .Take(20)
                .Select(u => new UserSearchDto(
                    u.Uid,
                    u.Username,
                    string.IsNullOrEmpty(u.Nickname) ? u.Username : u.Nickname,
                    u.Level,
                    string.IsNullOrEmpty(u.AvatarUrl) ? null : u.AvatarUrl,
                    AccountState.IsSupportActive(u, DateTimeOffset.UtcNow),
                    u.OnlineStatus,
                    u.LastSeenAt))
                .ToList();
            return Results.Ok(new { items = matched });
        });
    }

    // ------------------------------------------------------------------ 管理端：处罚 / IP 封禁 / 官方邮件 / 站内提醒

    private static void MapAdmin(WebApplication app)
    {
        app.MapGet("/api/admin/punishments", async (
            string? level,
            string? userId,
            int? page,
            int? pageSize,
            HttpContext context,
            AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            Guid? uid = Guid.TryParse(userId, out var parsed) ? parsed : null;
            var rows = (await db.Punishments.AsNoTracking().ToListAsync())
                .Where(p => (string.IsNullOrEmpty(level) || string.Equals(p.Level, level, StringComparison.OrdinalIgnoreCase))
                            && (uid is null || p.UserId == uid))
                .OrderByDescending(p => p.CreatedAt)
                .ToList();
            var users = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id);
            var now = DateTimeOffset.UtcNow;
            var size = Math.Clamp(pageSize ?? 20, 5, 100);
            var p = Math.Max(1, page ?? 1);
            var items = rows.Skip((p - 1) * size).Take(size).Select(row =>
            {
                users.TryGetValue(row.UserId, out var u);
                return ToAdminDto(row, u, now);
            }).ToList();
            return Results.Ok(new { items, total = rows.Count, page = p, pageSize = size });
        });

        app.MapPost("/api/admin/users/{id:guid}/punishments", async (
            Guid id,
            AdminPunishmentCreateRequest request,
            HttpContext context,
            AppDbContext db,
            IWebHostEnvironment env) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var target = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
            if (target is null || AccountState.IsDeleted(target))
            {
                return Results.NotFound(new { error = "用户不存在或已注销。" });
            }

            if (AdminGuard.IsProtectedAdmin(target))
            {
                return Results.BadRequest(new { error = "不能对管理员账号执行处罚操作。" });
            }

            var level = (request.Level ?? string.Empty).Trim().ToUpperInvariant();
            if (!Compliance.IsLevel(level))
            {
                return Results.BadRequest(new { error = "处罚等级无效（仅支持 A / B / C / D）。" });
            }

            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length < 2 || reason.Length > 300)
            {
                return Results.BadRequest(new { error = "处罚原因需为 2~300 字的说明。" });
            }

            var evidenceText = (request.EvidenceText ?? string.Empty).Trim();
            if (evidenceText.Length > 500)
            {
                return Results.BadRequest(new { error = "证据说明不能超过 500 字。" });
            }

            var now = DateTimeOffset.UtcNow;
            string? evidenceUrl = null;
            if (!string.IsNullOrWhiteSpace(request.EvidenceImage))
            {
                var (bytes, ext, imgError) = ImageDataHelper.Decode(request.EvidenceImage, EvidenceMaxBytes, "证据图片");
                if (imgError is not null || bytes is null || !ImageDataHelper.LooksLikeImage(bytes, ext))
                {
                    return Results.BadRequest(new { error = imgError ?? "证据图片格式不受支持（仅 jpg / png / gif / webp）。" });
                }

                var webRoot = WebRootOf(env);
                var dir = Path.Combine(webRoot, "evidence", target.Id.ToString("N"));
                Directory.CreateDirectory(dir);
                var fileName = $"{now.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}.{ext}";
                await File.WriteAllBytesAsync(Path.Combine(dir, fileName), bytes);
                evidenceUrl = $"/evidence/{target.Id:N}/{fileName}";
            }

            DateTimeOffset? expiresAt = null;
            var days = request.DurationDays ?? 0;
            if (level == "C" && days > 0)
            {
                if (days > 3650)
                {
                    return Results.BadRequest(new { error = "禁言时长超出范围（最多 3650 天，0 表示永久）。" });
                }

                expiresAt = now.AddDays(days);
            }

            var created = await Compliance.ApplyAsync(
                db, target, level, reason,
                evidenceText.Length == 0 ? null : evidenceText,
                evidenceUrl,
                expiresAt, "admin", admin.Id, admin.Username, now);

            AdminAudit.Add(db, admin, "user.punish", "user", target.Id.ToString(), target.Username,
                $"处罚 {level} 类：{reason}",
                $"到期：{(expiresAt is null ? "无（永久/不适用）" : ChinaTime.Format(expiresAt.Value))}；证据：{(evidenceText.Length == 0 ? "无文字" : "有文字")}{(evidenceUrl is null ? "" : " + 图片")}；连带生成：{string.Join("、", created.Select(c => c.Level))}");
            await db.SaveChangesAsync();

            return Results.Ok(new
            {
                ok = true,
                items = created.Select(c => ToAdminDto(c, target, now)).ToList(),
                message = "处罚已生效",
            });
        });

        app.MapPost("/api/admin/punishments/{id:guid}/revoke", async (
            Guid id,
            AdminReasonRequest request,
            HttpContext context,
            AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var p = await db.Punishments.FirstOrDefaultAsync(x => x.Id == id);
            if (p is null)
            {
                return Results.NotFound(new { error = "处罚记录不存在。" });
            }

            if (p.RevokedAt is not null)
            {
                return Results.BadRequest(new { error = "该处罚已撤销，无需重复操作。" });
            }

            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length < 2 || reason.Length > 300)
            {
                return Results.BadRequest(new { error = "撤销原因需为 2~300 字的说明。" });
            }

            var target = await db.Users.FirstOrDefaultAsync(u => u.Id == p.UserId);
            if (target is null)
            {
                return Results.NotFound(new { error = "处罚对应的用户不存在。" });
            }

            var now = DateTimeOffset.UtcNow;
            await Compliance.RevokeAsync(db, p, target, reason, now);
            AdminAudit.Add(db, admin, "punishment.revoke", "user", target.Id.ToString(), target.Username,
                $"撤销 {p.Level} 类处罚：{reason}", $"处罚记录 {p.Id}");
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/admin/ip-bans", async (HttpContext context, AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var now = DateTimeOffset.UtcNow;
            var rows = (await db.IpBans.AsNoTracking().ToListAsync())
                .OrderByDescending(b => b.CreatedAt)
                .Select(b => ToIpBanDto(b, now))
                .ToList();
            return Results.Ok(new { items = rows, total = rows.Count });
        });

        app.MapPost("/api/admin/ip-bans", async (AdminIpBanCreateRequest request, HttpContext context, AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var raw = (request.Ip ?? string.Empty).Trim();
            if (!IPAddress.TryParse(raw, out var parsedIp))
            {
                return Results.BadRequest(new { error = "IP 地址格式不正确。" });
            }

            var ip = parsedIp.ToString();
            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length < 2 || reason.Length > 300)
            {
                return Results.BadRequest(new { error = "封禁原因需为 2~300 字的说明。" });
            }

            var now = DateTimeOffset.UtcNow;
            var minutes = request.DurationMinutes ?? 0;
            if (minutes > 525600)
            {
                return Results.BadRequest(new { error = "封禁时长超出范围（最多 525600 分钟；0 表示永久）。" });
            }

            var active = (await db.IpBans.Where(b => b.Ip == ip).ToListAsync())
                .Any(b => b.LiftedAt is null && (b.IsPermanent || b.ExpiresAt is null || b.ExpiresAt > now));
            if (active)
            {
                return Results.BadRequest(new { error = "该 IP 已处于封禁状态。" });
            }

            var ban = new IpBan
            {
                Ip = ip,
                Reason = reason,
                Source = "admin",
                IsPermanent = minutes <= 0,
                ExpiresAt = minutes > 0 ? now.AddMinutes(minutes) : null,
                CreatedAt = now,
                CreatedByAdminId = admin.Id,
                CreatedByName = admin.Username,
            };
            db.IpBans.Add(ban);
            AdminAudit.Add(db, admin, "ip.ban", "ip", ip, ip, reason,
                ban.IsPermanent ? "永久封禁" : $"至 {ChinaTime.Format(ban.ExpiresAt!.Value)}");
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, item = ToIpBanDto(ban, now) });
        });

        app.MapDelete("/api/admin/ip-bans/{id:guid}", async (Guid id, [Microsoft.AspNetCore.Mvc.FromBody] AdminReasonRequest request, HttpContext context, AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var ban = await db.IpBans.FirstOrDefaultAsync(b => b.Id == id);
            if (ban is null)
            {
                return Results.NotFound(new { error = "封禁记录不存在。" });
            }

            if (ban.LiftedAt is not null)
            {
                return Results.BadRequest(new { error = "该封禁已解除。" });
            }

            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length < 2 || reason.Length > 300)
            {
                return Results.BadRequest(new { error = "解除原因需为 2~300 字的说明。" });
            }

            ban.LiftedAt = DateTimeOffset.UtcNow;
            ban.LiftReason = reason;
            AdminAudit.Add(db, admin, "ip.unban", "ip", ban.Ip, ban.Ip, reason);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/admin/official-mail", async (int? page, int? pageSize, HttpContext context, AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var official = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.IsSystem);
            if (official is null)
            {
                return Results.Ok(new { items = Array.Empty<object>(), total = 0, page = 1, pageSize = 20 });
            }

            var all = (await db.MailMessages.AsNoTracking().Where(m => m.ToUserId == official.Id && !m.RecipientDeleted).ToListAsync())
                .OrderByDescending(m => m.CreatedAt)
                .ToList();
            var replied = (await db.MailMessages.AsNoTracking()
                    .Where(m => m.ReplyToId != null && m.FromUserId == official.Id)
                    .Select(m => m.ReplyToId!.Value)
                    .ToListAsync())
                .ToHashSet();
            var size = Math.Clamp(pageSize ?? 20, 5, 100);
            var p = Math.Max(1, page ?? 1);
            var items = all.Skip((p - 1) * size).Take(size).Select(m => new
            {
                id = m.Id,
                fromUserId = m.FromUserId,
                fromName = m.FromName,
                fromAddress = m.FromAddress,
                subject = m.Subject,
                body = m.Body,
                createdAt = m.CreatedAt,
                readAt = m.ReadAt,
                replied = replied.Contains(m.Id),
            }).ToList();
            return Results.Ok(new { items, total = all.Count, page = p, pageSize = size });
        });

        app.MapPost("/api/admin/official-mail/{id:guid}/reply", async (
            Guid id,
            AdminReplyMailRequest request,
            HttpContext context,
            AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var original = await db.MailMessages.FirstOrDefaultAsync(m => m.Id == id);
            if (original is null || original.RecipientDeleted)
            {
                return Results.NotFound(new { error = "邮件不存在。" });
            }

            var official = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.IsSystem);
            if (official is null)
            {
                return Results.BadRequest(new { error = "官方账号尚未初始化。" });
            }

            if (original.ToUserId != official.Id)
            {
                return Results.BadRequest(new { error = "只能回复发给 MD3 官方的站内邮件。" });
            }

            var body = (request.Body ?? string.Empty).Trim();
            if (body.Length < 1 || body.Length > 2000)
            {
                return Results.BadRequest(new { error = "回复内容需为 1~2000 字。" });
            }

            var now = DateTimeOffset.UtcNow;
            original.ReadAt ??= now;
            var subject = original.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase)
                ? original.Subject
                : "Re: " + original.Subject;
            var reply = new MailMessage
            {
                FromUserId = official.Id,
                FromAddress = OfficialAccount.Address,
                FromName = OfficialAccount.DisplayName,
                ToUserId = original.FromUserId,
                ToAddress = original.FromAddress,
                ToName = original.FromName,
                Subject = subject.Length > 120 ? subject[..120] : subject,
                Body = body,
                ReplyToId = original.Id,
                CreatedAt = now,
                IsSystem = true,
            };
            db.MailMessages.Add(reply);

            if (original.FromUserId is { } fromUid)
            {
                db.AppNotifications.Add(new AppNotification
                {
                    UserId = fromUid,
                    Type = "mail",
                    Title = "MD3 官方回复了你的邮件",
                    Body = $"{subject}：{body}",
                    RelatedId = original.Id.ToString("N"),
                    CreatedAt = now,
                });
            }

            AdminAudit.Add(db, admin, "mail.reply", "user", original.FromUserId?.ToString() ?? "-", original.FromName,
                $"回复站内邮件「{original.Subject}」", body.Length > 200 ? body[..200] : body);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, replyId = reply.Id });
        });

        app.MapPost("/api/admin/users/{id:guid}/notify", async (
            Guid id,
            AdminUserNotifyRequest request,
            HttpContext context,
            AppDbContext db) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null)
            {
                return error!;
            }

            var target = await db.Users.FirstOrDefaultAsync(u => u.Id == id);
            if (target is null || AccountState.IsDeleted(target))
            {
                return Results.NotFound(new { error = "用户不存在或已注销。" });
            }

            var title = (request.Title ?? string.Empty).Trim();
            var body = (request.Body ?? string.Empty).Trim();
            if (title.Length < 1 || title.Length > 60)
            {
                return Results.BadRequest(new { error = "提醒标题需为 1~60 字。" });
            }

            if (body.Length < 1 || body.Length > 500)
            {
                return Results.BadRequest(new { error = "提醒内容需为 1~500 字。" });
            }

            var now = DateTimeOffset.UtcNow;
            db.AppNotifications.Add(new AppNotification
            {
                UserId = target.Id,
                Type = "admin",
                Title = title,
                Body = body,
                CreatedAt = now,
            });
            AdminAudit.Add(db, admin, "user.notify", "user", target.Id.ToString(), target.Username,
                $"发送站内提醒：{title}", body);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // ---------- v8.0：管理站来源 IP 白名单 ----------
        app.MapGet("/api/admin/allowlist", async (HttpContext context, AppDbContext db, IWebHostEnvironment env) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null) return error!;
            var items = ReadAllowList(env);
            return Results.Ok(new { items, enabled = items.Count > 0, currentIp = context.GetClientIp() });
        });

        app.MapPost("/api/admin/allowlist", async (AdminAllowListRequest request, HttpContext context, AppDbContext db, IWebHostEnvironment env) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null) return error!;
            var raw = (request.Ip ?? string.Empty).Trim();
            var valid = raw == "*" || System.Net.IPNetwork.TryParse(raw, out _);
            if (!valid) return Results.BadRequest(new { error = "请输入合法的 IP、CIDR 网段（如 203.0.113.0/24）或 *（放行全部）。" });
            var items = ReadAllowList(env);
            if (!items.Contains(raw)) items.Add(raw);
            WriteAllowList(env, items);
            AdminAudit.Add(db, admin, "allowlist.add", "allowlist", raw, raw, "添加管理站来源 IP 白名单", string.Join(", ", items));
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, items, enabled = items.Count > 0, currentIp = context.GetClientIp() });
        });

        app.MapPost("/api/admin/allowlist/remove", async (AdminAllowListRequest request, HttpContext context, AppDbContext db, IWebHostEnvironment env) =>
        {
            var (admin, error) = await AdminGuard.RequireAsync(context, db);
            if (admin is null) return error!;
            var raw = (request.Ip ?? string.Empty).Trim();
            var items = ReadAllowList(env);
            items.RemoveAll(x => x == raw);
            WriteAllowList(env, items);
            AdminAudit.Add(db, admin, "allowlist.remove", "allowlist", raw, raw, "移除管理站来源 IP 白名单", string.Join(", ", items));
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, items, enabled = items.Count > 0, currentIp = context.GetClientIp() });
        });
    }

    // ------------------------------------------------------------------ 辅助

    private static object ToAdminDto(Punishment p, User? user, DateTimeOffset now) => new
    {
        id = p.Id,
        userId = p.UserId,
        uid = user?.Uid ?? 0,
        username = user?.Username ?? "(已删除用户)",
        nickname = user is null ? "(已删除用户)" : (string.IsNullOrEmpty(user.Nickname) ? user.Username : user.Nickname),
        level = p.Level,
        levelTitle = Compliance.LevelTitle(p.Level),
        reason = p.Reason,
        evidenceText = p.EvidenceText,
        evidenceUrl = p.EvidenceUrl,
        source = p.Source,
        sourceLabel = SourceLabel(p.Source),
        adminName = p.AdminName,
        createdAt = p.CreatedAt,
        expiresAt = p.ExpiresAt,
        revokedAt = p.RevokedAt,
        revokeReason = p.RevokeReason,
        revoked = p.RevokedAt is not null,
        active = p.RevokedAt is null && (p.ExpiresAt is null || p.ExpiresAt > now),
    };

    private static object ToIpBanDto(IpBan b, DateTimeOffset now) => new
    {
        id = b.Id,
        ip = b.Ip,
        reason = b.Reason,
        source = b.Source,
        sourceLabel = SourceLabel(b.Source),
        isPermanent = b.IsPermanent,
        expiresAt = b.ExpiresAt,
        createdAt = b.CreatedAt,
        createdByName = b.CreatedByName,
        liftedAt = b.LiftedAt,
        liftReason = b.LiftReason,
        active = b.LiftedAt is null && (b.IsPermanent || b.ExpiresAt is null || b.ExpiresAt > now),
    };

    private static string SourceLabel(string? source) => source switch
    {
        "admin" => "管理员处罚",
        "overseas" => "境外访问三振",
        "auto-b" => "B 类累计 2 次自动升 A",
        "auto-d" => "D 类累计 3 次自动转 C",
        "auto-punish" => "同 IP 关联处罚自动封禁",
        "rate" => "请求过频临时封禁",
        "overseas-ban" => "境外访问自动封 IP",
        "system" => "系统",
        _ => source ?? "—",
    };

    private static string? ValidateNickname(string nick)
    {
        if (nick.Length < 2 || nick.Length > 16)
        {
            return "昵称长度需为 2~16 个字符。";
        }

        if (nick.Any(c => char.IsControl(c) || c == '\u0000'))
        {
            return "昵称不能包含控制字符或换行。";
        }

        if (nick.Contains('@'))
        {
            return "昵称不能包含 @ 字符。";
        }

        return null;
    }

    private static string WebRootOf(IWebHostEnvironment env)
        => string.IsNullOrEmpty(env.WebRootPath) ? Path.Combine(env.ContentRootPath, "wwwroot") : env.WebRootPath;

    // ---------- v8.0：管理站来源 IP 白名单（admin-allowlist.json；空 = 不限制） ----------

    private static string AllowFileOf(IWebHostEnvironment env) => Path.Combine(env.ContentRootPath, "admin-allowlist.json");

    private static List<string> ReadAllowList(IWebHostEnvironment env)
    {
        try
        {
            var file = AllowFileOf(env);
            if (!File.Exists(file))
            {
                return new List<string>();
            }

            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)) ?? new List<string>();
        }
        catch
        {
            return new List<string>();
        }
    }

    private static void WriteAllowList(IWebHostEnvironment env, List<string> items)
        => File.WriteAllText(AllowFileOf(env), System.Text.Json.JsonSerializer.Serialize(items));
}

public sealed record NicknameChangeRequest(string? Nickname);
public sealed record OnlineStatusUpdateRequest(string? Status);
public sealed record AccountDeleteRequest(string? Mode, string? Password);
public sealed record UserSearchDto(int Uid, string Username, string Nickname, int Level, string? AvatarUrl, bool IsSupport, string? OnlineStatus, DateTimeOffset? LastSeenAt);
public sealed record AdminPunishmentCreateRequest(string? Level, string? Reason, string? EvidenceText, string? EvidenceImage, int? DurationDays);
public sealed record AdminReasonRequest(string? Reason);
public sealed record AdminIpBanCreateRequest(string? Ip, string? Reason, int? DurationMinutes);
public sealed record AdminReplyMailRequest(string? Body);
public sealed record AdminUserNotifyRequest(string? Title, string? Body);
public sealed record AdminAllowListRequest(string? Ip);
