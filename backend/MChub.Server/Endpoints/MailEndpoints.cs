using Microsoft.EntityFrameworkCore;
using MChub.Server.Data;
using MChub.Server.Services;

namespace MChub.Server.Endpoints;

/// <summary>v8.0 P0：MD3 站内邮箱（md3-&lt;UID&gt;@mchub.local），收件箱 / 发件箱 / 写邮件 / 回复 / 未读。</summary>
public static class MailEndpoints
{
    private const int DefaultPageSize = 20;

    public static void MapMailEndpoints(this WebApplication app)
    {
        app.MapGet("/api/mail", async (string? folder, int? page, int? pageSize, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var box = (folder ?? "inbox").Trim().ToLowerInvariant() == "sent" ? "sent" : "inbox";
            var all = await db.MailMessages.AsNoTracking().ToListAsync();
            var mine = box == "sent"
                ? all.Where(m => m.FromUserId == me && !m.SenderDeleted).ToList()
                : all.Where(m => m.ToUserId == me && !m.RecipientDeleted).ToList();
            var ordered = mine.OrderByDescending(m => m.CreatedAt).ToList();
            var size = Math.Clamp(pageSize ?? DefaultPageSize, 5, 50);
            var p = Math.Max(1, page ?? 1);
            var unread = all.Count(m => m.ToUserId == me && !m.RecipientDeleted && m.ReadAt is null);
            var items = ordered.Skip((p - 1) * size).Take(size).Select(m => new MailItemDto(
                m.Id,
                box,
                m.FromUserId,
                m.FromName,
                m.FromAddress,
                m.ToUserId,
                m.ToName,
                m.ToAddress,
                m.Subject,
                m.Body,
                m.CreatedAt,
                m.ReadAt,
                m.ReadAt is not null,
                m.ReplyToId,
                m.IsSystem,
                box == "inbox" && m.FromUserId is not null && !m.IsSystem)).ToList();
            return Results.Ok(new { items, total = ordered.Count, unread, page = p, pageSize = size, myAddress = OfficialAccount.AddressOf(await UidOf(db, me)) });
        });

        app.MapGet("/api/mail/unread", async (HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var all = await db.MailMessages.AsNoTracking()
                .Where(m => m.ToUserId == me && !m.RecipientDeleted)
                .Select(m => new { m.ReadAt })
                .ToListAsync();
            return Results.Ok(new { unread = all.Count(m => m.ReadAt is null) });
        });

        app.MapPost("/api/mail", async (MailSendRequest request, HttpContext context, AppDbContext db) =>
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
            if (AccountState.IsMutedActive(user, now))
            {
                var remain = AccountState.FormatRemaining(user.MutedUntil, now);
                return Results.Json(new { error = $"你已被禁言（剩余 {remain}），暂时不能发送邮件。" }, statusCode: 403);
            }

            if (user.OnlineRestricted)
            {
                return Results.Json(new { error = "你的在线功能已被停用，暂时不能发送邮件。" }, statusCode: 403);
            }

            var toAddress = (request.To ?? string.Empty).Trim().ToLowerInvariant();
            var to = await ResolveAddressAsync(db, toAddress);
            if (to is null)
            {
                return Results.NotFound(new { error = "收件人不存在。请填写站内邮箱地址（格式 md3-<UID>@mchub.local）。" });
            }

            if (to.Id == me)
            {
                return Results.BadRequest(new { error = "不能给自己发邮件。" });
            }

            var subject = (request.Subject ?? string.Empty).Trim();
            if (subject.Length == 0)
            {
                subject = "(无主题)";
            }

            if (subject.Length > 80)
            {
                return Results.BadRequest(new { error = "邮件主题不能超过 80 个字。" });
            }

            var body = (request.Body ?? string.Empty).Trim();
            if (body.Length < 1 || body.Length > 2000)
            {
                return Results.BadRequest(new { error = "邮件正文需为 1~2000 个字。" });
            }

            Guid? replyTo = null;
            if (request.ReplyToId is { } rid && rid != Guid.Empty)
            {
                var original = await db.MailMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == rid);
                if (original is not null
                    && ((original.ToUserId == me && !original.RecipientDeleted) || (original.FromUserId == me && !original.SenderDeleted)))
                {
                    replyTo = rid;
                }
            }

            var mail = new MailMessage
            {
                FromUserId = user.Id,
                FromAddress = OfficialAccount.AddressOf(user.Uid),
                FromName = Display(user),
                ToUserId = to.Id,
                ToAddress = OfficialAccount.AddressOf(to.Uid),
                ToName = to.IsSystem ? OfficialAccount.DisplayName : Display(to),
                Subject = subject,
                Body = body,
                ReplyToId = replyTo,
                CreatedAt = now,
                IsSystem = false,
            };
            db.MailMessages.Add(mail);
            user.LastSeenAt = now;
            await db.SaveChangesAsync();
            return Results.Created($"/api/mail/{mail.Id}", new { ok = true, id = mail.Id });
        });

        app.MapPost("/api/mail/{id:guid}/read", async (Guid id, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var mail = await db.MailMessages.FirstOrDefaultAsync(m => m.Id == id && m.ToUserId == me && !m.RecipientDeleted);
            if (mail is not null && mail.ReadAt is null)
            {
                mail.ReadAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/mail/read-all", async (HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var now = DateTimeOffset.UtcNow;
            var rows = await db.MailMessages.Where(m => m.ToUserId == me && !m.RecipientDeleted && m.ReadAt == null).ToListAsync();
            foreach (var m in rows)
            {
                m.ReadAt = now;
            }

            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, count = rows.Count });
        });

        app.MapDelete("/api/mail/{id:guid}", async (Guid id, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var mail = await db.MailMessages.FirstOrDefaultAsync(m => m.Id == id);
            if (mail is null)
            {
                return Results.Ok(new { ok = true });
            }

            var changed = false;
            if (mail.ToUserId == me && !mail.RecipientDeleted)
            {
                mail.RecipientDeleted = true;
                changed = true;
            }

            if (mail.FromUserId == me && !mail.SenderDeleted)
            {
                mail.SenderDeleted = true;
                changed = true;
            }

            if (changed)
            {
                await db.SaveChangesAsync();
            }

            return Results.Ok(new { ok = true });
        });
    }

    private static async Task<int> UidOf(AppDbContext db, Guid id)
        => await db.Users.AsNoTracking().Where(u => u.Id == id).Select(u => u.Uid).FirstOrDefaultAsync();

    private static string Display(User u) => string.IsNullOrEmpty(u.Nickname) ? u.Username : u.Nickname;

    private static async Task<User?> ResolveAddressAsync(AppDbContext db, string address)
    {
        var normalized = (address ?? string.Empty).Trim().ToLowerInvariant();
        var prefix = normalized.StartsWith("md3-", StringComparison.Ordinal) ? normalized[4..] : string.Empty;
        var at = prefix.IndexOf('@');
        if (at <= 0)
        {
            return null;
        }

        var domain = prefix[at..];
        if (!string.Equals(domain, "@mchub.local", StringComparison.Ordinal))
        {
            return null;
        }

        if (!int.TryParse(prefix[..at], out var uid) || uid < 0)
        {
            return null;
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Uid == uid && u.DeletedAt == null);
        if (user is null)
        {
            return null;
        }

        return user.IsSystem ? user : user;
    }
}

public sealed record MailSendRequest(string? To, string? Subject, string? Body, Guid? ReplyToId = null);

public sealed record MailItemDto(
    Guid Id,
    string Folder,
    Guid? FromUserId,
    string FromName,
    string FromAddress,
    Guid? ToUserId,
    string ToName,
    string ToAddress,
    string Subject,
    string Body,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ReadAt,
    bool IsRead,
    Guid? ReplyToId,
    bool IsSystem,
    bool CanReply);
