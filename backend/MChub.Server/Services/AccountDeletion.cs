using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using MChub.Server.Data;

namespace MChub.Server.Services;

/// <summary>v8.0：用户自助注销（彻底清除数据 / 永久注销）。</summary>
public static class AccountDeletion
{
    public static async Task DeleteAsync(AppDbContext db, User user, string mode, string? ip, DateTimeOffset now)
    {
        var id = user.Id;
        var originalName = user.Username;
        var clear = mode == "clear";

        // 会话 / 通知 / 群成员关系
        db.RefreshTokens.RemoveRange(await db.RefreshTokens.Where(t => t.UserId == id).ToListAsync());
        db.AppNotifications.RemoveRange(await db.AppNotifications.Where(n => n.UserId == id).ToListAsync());
        db.GroupMembers.RemoveRange(await db.GroupMembers.Where(m => m.UserId == id).ToListAsync());

        // 好友 / 私聊 / 收藏 / 离线头像
        db.UserFavorites.RemoveRange(await db.UserFavorites.Where(f => f.UserId == id).ToListAsync());
        db.FriendSettings.RemoveRange(await db.FriendSettings.Where(s => s.UserId == id || s.FriendUserId == id).ToListAsync());
        db.FriendRequests.RemoveRange(await db.FriendRequests.Where(r => r.FromUserId == id || r.ToUserId == id).ToListAsync());
        db.ChatMessages.RemoveRange(await db.ChatMessages.Where(m => m.FromUserId == id || m.ToUserId == id).ToListAsync());
        db.OfflineAvatars.RemoveRange(await db.OfflineAvatars.Where(a => a.UserId == id).ToListAsync());

        // 群消息：彻底清空模式下清掉发言内容（保留占位以便群聊上下文不乱）
        var groupMsgs = await db.GroupMessages.Where(m => m.UserId == id).ToListAsync();
        if (clear)
        {
            foreach (var g in groupMsgs)
            {
                g.Text = "【该消息已随账号清除】";
                g.IsDeleted = true;
            }
        }

        // 站内邮件：按会话方向隐藏 / 清除
        var mailsFrom = await db.MailMessages.Where(m => m.FromUserId == id).ToListAsync();
        foreach (var m in mailsFrom)
        {
            m.SenderDeleted = true;
            if (clear)
            {
                m.Body = "【该邮件内容已随账号清除】";
            }
        }

        var mailsTo = await db.MailMessages.Where(m => m.ToUserId == id).ToListAsync();
        foreach (var m in mailsTo)
        {
            m.RecipientDeleted = true;
        }

        // 举报 / 处罚 / 审核 / 审计记录保留用于合规审计（不展示给其他用户）

        if (clear)
        {
            user.Email = $"deleted-{id:N}@deleted.local";
            user.Username = $"已注销用户_{id.ToString("N")[..8]}";
            user.Nickname = "已注销用户";
            user.AvatarUrl = null;
            user.SettingsJson = null;
            user.RegisterIp = null;
            user.LastIp = null;
            user.PasswordHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            user.PasswordSalt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            user.IsSupport = false;
            user.SupportExpiresAt = null;
            user.Level = 1;
            user.Experience = 0;
            user.IsBanned = false;
            user.BannedUntil = null;
            user.BanReason = null;
            user.IsMuted = false;
            user.MutedUntil = null;
            user.MuteReason = null;
            user.OnlineRestricted = false;
            user.OnlineRestrictedAt = null;
            user.OnlineRestrictedReason = null;
            user.RulesAcceptedVersion = null;
            user.RulesAcceptedAt = null;
            user.NicknameChangedAt = null;
        }
        else
        {
            user.Nickname = "已注销用户";
            user.AvatarUrl = null;
            user.SettingsJson = null;
            user.IsSupport = false;
            user.SupportExpiresAt = null;
        }

        user.OnlineStatus = null;
        user.OnlineStatusAt = null;
        user.DeletedAt = now;
        user.TokenVersion++;
        user.LastSeenAt = now;

        db.AdminAuditLogs.Add(new AdminAuditLog
        {
            AdminId = Guid.Empty,
            AdminName = "系统",
            Action = clear ? "user.self-delete-clear" : "user.self-delete-permanent",
            TargetType = "user",
            TargetId = id.ToString(),
            TargetName = originalName,
            Reason = clear ? "用户自行彻底清除数据并注销" : "用户自行永久注销（保留账号标识，不可登录、不可查找）",
            Detail = ip,
            CreatedAt = now,
        });

        await db.SaveChangesAsync();
    }
}
