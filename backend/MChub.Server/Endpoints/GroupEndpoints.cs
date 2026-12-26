using Microsoft.EntityFrameworkCore;
using MChub.Server.Data;
using MChub.Server.Services;

namespace MChub.Server.Endpoints;

/// <summary>v8.0 P0：群组（公开群 / 私密群 / 交友广场全员大群）、群聊与消息级举报。</summary>
public static class GroupEndpoints
{
    private const int MaxGroupsOwned = 10;
    private const int MaxGroupMessageLength = 1000;

    public static void MapGroupEndpoints(this WebApplication app)
    {
        // 我的群组列表（公开群、我加入的私密群、交友广场）
        app.MapGet("/api/groups", async (HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var now = DateTimeOffset.UtcNow;
            var all = await db.ChatGroups.AsNoTracking().ToListAsync();
            var myMembers = (await db.GroupMembers.AsNoTracking().Where(m => m.UserId == me).ToListAsync())
                .ToDictionary(m => m.GroupId);
            var visible = all.Where(g => g.IsPlaza || g.IsPublic || myMembers.ContainsKey(g.Id)).ToList();

            var memberRows = await db.GroupMembers.AsNoTracking().ToListAsync();
            var counts = memberRows.GroupBy(m => m.GroupId).ToDictionary(g => g.Key, g => g.Count());

            var allMsgs = await db.GroupMessages.AsNoTracking().ToListAsync();
            var lastByGroup = allMsgs.Where(m => !m.IsDeleted)
                .GroupBy(m => m.GroupId)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.CreatedAt).First());

            var userIds = visible.Select(g => g.OwnerId)
                .Concat(lastByGroup.Values.Select(m => m.UserId))
                .Distinct().ToList();
            var users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id);

            var items = visible.Select(g =>
            {
                myMembers.TryGetValue(g.Id, out var mem);
                var joinedAt = mem?.JoinedAt ?? DateTimeOffset.MinValue;
                var readAt = mem?.LastReadAt;
                var last = lastByGroup.GetValueOrDefault(g.Id);
                var unread = mem is null ? 0 : allMsgs.Count(m => m.GroupId == g.Id && m.UserId != me && !m.IsDeleted
                    && m.CreatedAt > (readAt ?? joinedAt));
                var ownerName = users.TryGetValue(g.OwnerId, out var owner) ? Display(owner) : "已注销用户";
                var lastSender = last is not null && users.TryGetValue(last.UserId, out var ls) ? Display(ls) : null;
                return new GroupSummaryDto(
                    g.Id,
                    g.Name,
                    g.Description,
                    g.IsPlaza,
                    g.IsPublic,
                    g.OwnerId,
                    ownerName,
                    counts.GetValueOrDefault(g.Id),
                    g.MaxMembers,
                    mem?.Role,
                    mem?.DoNotDisturb ?? true,
                    g.Announcement,
                    g.AnnouncementUpdatedAt,
                    last is null ? null : Trim(last.Text, 80),
                    lastSender,
                    last?.CreatedAt,
                    unread,
                    g.CreatedAt);
            })
            .OrderByDescending(x => x.IsPlaza)
            .ThenByDescending(x => x.LastMessageAt ?? x.CreatedAt)
            .ToList();

            return Results.Ok(new { items });
        });

        // 单个群详情（成员列表 + 我的身份）
        app.MapGet("/api/groups/{id:guid}", async (Guid id, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var members = await db.GroupMembers.AsNoTracking().Where(m => m.GroupId == id).ToListAsync();
            var mem = members.FirstOrDefault(m => m.UserId == me);
            if (mem is null && !g.IsPublic && !g.IsPlaza)
            {
                return Results.Json(new { error = "这是私密群，仅受邀成员可见。" }, statusCode: 403);
            }

            var ids = members.Select(m => m.UserId).ToList();
            var users = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id);
            var ownerName = users.TryGetValue(g.OwnerId, out var owner) ? Display(owner) : "已注销用户";
            var memberDtos = members
                .Where(m => users.ContainsKey(m.UserId))
                .Select(m =>
                {
                    var u = users[m.UserId];
                    return new GroupMemberDto(
                        u.Id,
                        u.Uid,
                        u.Username,
                        Display(u),
                        string.IsNullOrEmpty(u.AvatarUrl) ? null : u.AvatarUrl,
                        u.Level,
                        AccountState.IsSupportActive(u, DateTimeOffset.UtcNow),
                        m.Role,
                        m.JoinedAt,
                        m.MuteUntil is { } mu && mu > DateTimeOffset.UtcNow ? mu : null,
                        m.MuteReason,
                        u.OnlineStatus,
                        u.LastSeenAt);
                })
                .OrderByDescending(m => m.Role == "owner")
                .ThenByDescending(m => m.Role == "admin")
                .ThenBy(m => m.JoinedAt)
                .ToList();

            var now = DateTimeOffset.UtcNow;
            var summary = new GroupSummaryDto(
                g.Id, g.Name, g.Description, g.IsPlaza, g.IsPublic, g.OwnerId, ownerName,
                members.Count, g.MaxMembers, mem?.Role, mem?.DoNotDisturb ?? true,
                g.Announcement, g.AnnouncementUpdatedAt, null, null, null, 0, g.CreatedAt);

            return Results.Ok(new
            {
                group = summary,
                members = memberDtos,
                me = mem is null ? null : new
                {
                    role = mem.Role,
                    doNotDisturb = mem.DoNotDisturb,
                    mutedUntil = mem.MuteUntil is { } mu2 && mu2 > now ? mu2 : (DateTimeOffset?)null,
                    muteReason = mem.MuteReason,
                    lastReadAt = mem.LastReadAt,
                },
            });
        });

        // 创建群组（公开群 / 私密群）
        app.MapPost("/api/groups", async (GroupCreateRequest request, HttpContext context, AppDbContext db) =>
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
            if (AccountState.IsBannedActive(user, now))
            {
                return Results.Json(new { error = "账号已被封禁，无法创建群组。" }, statusCode: 403);
            }

            if (user.OnlineRestricted)
            {
                return Results.Json(new { error = "你的在线功能已被停用，暂时不能创建群组。" }, statusCode: 403);
            }

            var name = (request.Name ?? string.Empty).Trim();
            var description = (request.Description ?? string.Empty).Trim();
            if (name.Length is < 2 or > 20)
            {
                return Results.BadRequest(new { error = "群名称需为 2~20 个字。" });
            }

            if (description.Length > 200)
            {
                return Results.BadRequest(new { error = "群介绍不能超过 200 字。" });
            }

            var existing = (await db.ChatGroups.AsNoTracking().Select(g => new { g.Name, g.IsPlaza }).ToListAsync())
                .Any(g => !g.IsPlaza && string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
            if (existing)
            {
                return Results.Conflict(new { error = "该群名称已被使用，请换一个。" });
            }

            var ownedCount = await db.ChatGroups.CountAsync(g => g.OwnerId == me && !g.IsPlaza);
            if (ownedCount >= MaxGroupsOwned)
            {
                return Results.BadRequest(new { error = $"每人最多创建 {MaxGroupsOwned} 个群组。" });
            }

            var maxMembers = AccountState.IsSupportActive(user, now) ? 500 : 100;
            var group = new ChatGroup
            {
                Name = name,
                Description = description,
                OwnerId = me,
                IsPublic = request.IsPublic ?? true,
                IsPlaza = false,
                MaxMembers = maxMembers,
                CreatedAt = now,
            };
            db.ChatGroups.Add(group);
            await db.SaveChangesAsync();

            db.GroupMembers.Add(new GroupMember { GroupId = group.Id, UserId = me, Role = "owner", JoinedAt = now });
            var added = 1;

            // 建群时可附带初始成员（只能是被邀请的好友）
            var requested = (request.MemberIds ?? []).Where(x => x != me).Distinct().Take(maxMembers - 1).ToList();
            if (requested.Count > 0)
            {
                var friendIds = (await db.FriendRequests.AsNoTracking()
                        .Where(f => f.Status == "accepted" && (f.FromUserId == me || f.ToUserId == me))
                        .Select(f => new { f.FromUserId, f.ToUserId })
                        .ToListAsync())
                    .Select(f => f.FromUserId == me ? f.ToUserId : f.FromUserId)
                    .ToHashSet();
                var valid = requested.Where(friendIds.Contains).ToList();
                var existingUsers = (await db.Users.AsNoTracking()
                        .Where(u => valid.Contains(u.Id) && u.DeletedAt == null)
                        .Select(u => u.Id).ToListAsync())
                    .ToHashSet();
                foreach (var uid in valid.Where(existingUsers.Contains))
                {
                    db.GroupMembers.Add(new GroupMember { GroupId = group.Id, UserId = uid, Role = "member", JoinedAt = now });
                    added++;
                }
            }

            await db.SaveChangesAsync();
            return Results.Created($"/api/groups/{group.Id}", new
            {
                ok = true,
                group = new { id = group.Id, name = group.Name, isPublic = group.IsPublic, memberCount = added, maxMembers = group.MaxMembers },
            });
        });

        // 加入公开群（好友也可通过邀请被加入）
        app.MapPost("/api/groups/{id:guid}/join", async (Guid id, HttpContext context, AppDbContext db) =>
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

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var now = DateTimeOffset.UtcNow;
            if (user.OnlineRestricted)
            {
                return Results.Json(new { error = "你的在线功能已被停用，暂时不能加入群组。" }, statusCode: 403);
            }

            if (await db.GroupMembers.AnyAsync(m => m.GroupId == id && m.UserId == me))
            {
                return Results.Ok(new { ok = true, already = true });
            }

            if (!g.IsPublic && !g.IsPlaza)
            {
                return Results.Json(new { error = "这是私密群，仅能通过群主或管理员邀请加入。" }, statusCode: 403);
            }

            var count = await db.GroupMembers.CountAsync(m => m.GroupId == id);
            if (count >= g.MaxMembers)
            {
                return Results.BadRequest(new { error = "群成员已满。" });
            }

            db.GroupMembers.Add(new GroupMember { GroupId = id, UserId = me, Role = "member", JoinedAt = now, DoNotDisturb = g.IsPlaza });
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // 退出群组（群主不可直接退；交友广场不可退）
        app.MapPost("/api/groups/{id:guid}/leave", async (Guid id, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            if (g.IsPlaza)
            {
                return Results.BadRequest(new { error = "交友广场是全员大群，不能退出。" });
            }

            var mem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (mem is null)
            {
                return Results.Ok(new { ok = true });
            }

            if (mem.Role == "owner")
            {
                return Results.BadRequest(new { error = "群主不能直接退出，请先转让群主或解散群组。" });
            }

            db.GroupMembers.Remove(mem);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // 解散群组（仅群主）
        app.MapPost("/api/groups/{id:guid}/dissolve", async (Guid id, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            if (g.IsPlaza)
            {
                return Results.BadRequest(new { error = "交友广场是系统大群，不能解散。" });
            }

            if (g.OwnerId != me)
            {
                return Results.Json(new { error = "只有群主才能解散群组。" }, statusCode: 403);
            }

            db.GroupMembers.RemoveRange(await db.GroupMembers.Where(m => m.GroupId == id).ToListAsync());
            db.GroupMessages.RemoveRange(await db.GroupMessages.Where(m => m.GroupId == id).ToListAsync());
            db.ChatGroups.Remove(g);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // 邀请 / 添加成员（群主或管理员）
        app.MapPost("/api/groups/{id:guid}/members", async (Guid id, GroupInviteRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var myMem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (g.OwnerId != me && myMem?.Role != "admin")
            {
                return Results.Json(new { error = "只有群主或管理员才能添加成员。" }, statusCode: 403);
            }

            var members = await db.GroupMembers.Where(m => m.GroupId == id).ToListAsync();
            var existing = members.Select(m => m.UserId).ToHashSet();
            var wanted = (request.UserIds ?? []).Where(x => !existing.Contains(x)).Distinct().ToList();
            var users = await db.Users.AsNoTracking()
                .Where(u => wanted.Contains(u.Id) && u.DeletedAt == null)
                .Select(u => u.Id)
                .ToListAsync();
            var room = g.MaxMembers - members.Count;
            var added = new List<Guid>();
            var now = DateTimeOffset.UtcNow;
            foreach (var uid in users)
            {
                if (added.Count >= room)
                {
                    break;
                }

                db.GroupMembers.Add(new GroupMember { GroupId = id, UserId = uid, Role = "member", JoinedAt = now, DoNotDisturb = g.IsPlaza });
                added.Add(uid);
            }

            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, added = added.Count, full = users.Count > added.Count });
        });

        // 移除成员（群主/管理员踢人）或自行退出
        app.MapDelete("/api/groups/{id:guid}/members/{userId:guid}", async (Guid id, Guid userId, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            if (g.IsPlaza)
            {
                return Results.BadRequest(new { error = "交友广场是全员大群，不能移除成员。" });
            }

            var members = await db.GroupMembers.Where(m => m.GroupId == id).ToListAsync();
            var myMem = members.FirstOrDefault(m => m.UserId == me);
            var target = members.FirstOrDefault(m => m.UserId == userId);
            if (target is null)
            {
                return Results.Ok(new { ok = true });
            }

            if (userId == me)
            {
                if (target.Role == "owner")
                {
                    return Results.BadRequest(new { error = "群主不能直接退出，请先转让群主或解散群组。" });
                }
            }
            else
            {
                if (g.OwnerId != me && myMem?.Role != "admin")
                {
                    return Results.Json(new { error = "只有群主或管理员才能移除成员。" }, statusCode: 403);
                }

                if (target.Role == "owner")
                {
                    return Results.BadRequest(new { error = "不能移除群主。" });
                }

                if (myMem?.Role == "admin" && target.Role == "admin")
                {
                    return Results.Json(new { error = "管理员不能移除其他管理员。" }, statusCode: 403);
                }
            }

            db.GroupMembers.Remove(target);
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // 设置 / 取消管理员（仅群主）
        app.MapPost("/api/groups/{id:guid}/members/{userId:guid}/role", async (Guid id, Guid userId, GroupRoleRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            if (g.OwnerId != me)
            {
                return Results.Json(new { error = "只有群主才能设置管理员。" }, statusCode: 403);
            }

            var role = (request.Role ?? string.Empty).Trim().ToLowerInvariant();
            if (role != "admin" && role != "member")
            {
                return Results.BadRequest(new { error = "角色只能设为 admin 或 member。" });
            }

            var target = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == userId);
            if (target is null)
            {
                return Results.NotFound(new { error = "该用户不是群成员。" });
            }

            if (target.Role == "owner")
            {
                return Results.BadRequest(new { error = "不能修改群主的角色。" });
            }

            target.Role = role;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, role });
        });

        // 禁言 / 解除禁言（群主或管理员；管理员不能禁言管理员）
        app.MapPost("/api/groups/{id:guid}/members/{userId:guid}/mute", async (Guid id, Guid userId, GroupMuteRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var members = await db.GroupMembers.Where(m => m.GroupId == id).ToListAsync();
            var myMem = members.FirstOrDefault(m => m.UserId == me);
            if (g.OwnerId != me && myMem?.Role != "admin")
            {
                return Results.Json(new { error = "只有群主或管理员才能禁言成员。" }, statusCode: 403);
            }

            var target = members.FirstOrDefault(m => m.UserId == userId);
            if (target is null)
            {
                return Results.NotFound(new { error = "该用户不是群成员。" });
            }

            if (target.Role == "owner")
            {
                return Results.BadRequest(new { error = "不能禁言群主。" });
            }

            if (myMem?.Role == "admin" && target.Role == "admin")
            {
                return Results.Json(new { error = "管理员不能禁言其他管理员。" }, statusCode: 403);
            }

            var minutes = request.DurationMinutes ?? 0;
            if (minutes > 525600)
            {
                return Results.BadRequest(new { error = "禁言时长超出范围（最多 525600 分钟；0 表示永久）。" });
            }

            var now = DateTimeOffset.UtcNow;
            target.MuteUntil = minutes <= 0 ? now.AddYears(100) : now.AddMinutes(minutes);
            target.MuteReason = (request.Reason ?? string.Empty).Trim() is { Length: > 0 } r ? Trim(r, 200) : null;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, mutedUntil = target.MuteUntil });
        });

        app.MapPost("/api/groups/{id:guid}/members/{userId:guid}/unmute", async (Guid id, Guid userId, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var myMem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (g.OwnerId != me && myMem?.Role != "admin")
            {
                return Results.Json(new { error = "只有群主或管理员才能解除禁言。" }, statusCode: 403);
            }

            var target = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == userId);
            if (target is null)
            {
                return Results.NotFound(new { error = "该用户不是群成员。" });
            }

            if (myMem?.Role == "admin" && target.Role == "admin")
            {
                return Results.Json(new { error = "管理员不能操作其他管理员。" }, statusCode: 403);
            }

            target.MuteUntil = null;
            target.MuteReason = null;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // 转让群主（仅群主）
        app.MapPost("/api/groups/{id:guid}/transfer", async (Guid id, GroupTransferRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            if (g.IsPlaza)
            {
                return Results.BadRequest(new { error = "交友广场是系统大群，不能转让。" });
            }

            if (g.OwnerId != me)
            {
                return Results.Json(new { error = "只有群主才能转让群主。" }, statusCode: 403);
            }

            if (request.UserId is not { } targetId || targetId == me)
            {
                return Results.BadRequest(new { error = "请选择另一位群成员作为新群主。" });
            }

            var members = await db.GroupMembers.Where(m => m.GroupId == id).ToListAsync();
            var target = members.FirstOrDefault(m => m.UserId == targetId);
            if (target is null)
            {
                return Results.NotFound(new { error = "该用户不是群成员。" });
            }

            foreach (var m in members)
            {
                if (m.UserId == me)
                {
                    m.Role = "admin";
                }
                else if (m.UserId == targetId)
                {
                    m.Role = "owner";
                }
            }

            g.OwnerId = targetId;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true });
        });

        // 群公告（群主或管理员）
        app.MapPut("/api/groups/{id:guid}/announcement", async (Guid id, GroupAnnouncementRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var myMem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (g.OwnerId != me && myMem?.Role != "admin")
            {
                return Results.Json(new { error = "只有群主或管理员才能发布群公告。" }, statusCode: 403);
            }

            var text = (request.Text ?? string.Empty).Trim();
            if (text.Length > 500)
            {
                return Results.BadRequest(new { error = "群公告不能超过 500 字。" });
            }

            g.Announcement = text.Length == 0 ? null : text;
            g.AnnouncementUpdatedAt = text.Length == 0 ? null : DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, announcement = g.Announcement, announcementUpdatedAt = g.AnnouncementUpdatedAt });
        });

        // 群消息：拉取（成员）。after=上次最后一条消息 id；不传返回最近 50 条
        app.MapGet("/api/groups/{id:guid}/messages", async (Guid id, string? after, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var g = await db.ChatGroups.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var isMember = await db.GroupMembers.AnyAsync(m => m.GroupId == id && m.UserId == me);
            if (!isMember && !g.IsPublic && !g.IsPlaza)
            {
                return Results.Json(new { error = "你不在该群中。" }, statusCode: 403);
            }

            var all = (await db.GroupMessages.AsNoTracking().Where(m => m.GroupId == id).ToListAsync())
                .OrderBy(m => m.CreatedAt)
                .ThenBy(m => m.Id)
                .ToList();

            List<GroupMessage> slice;
            if (!string.IsNullOrWhiteSpace(after) && Guid.TryParse(after, out var afterId))
            {
                var idx = all.FindIndex(m => m.Id == afterId);
                slice = idx >= 0 ? all.Skip(idx + 1).Take(100).ToList() : all.TakeLast(50).ToList();
            }
            else
            {
                slice = all.TakeLast(50).ToList();
            }

            var senderIds = slice.Select(m => m.UserId).Distinct().ToList();
            var users = await db.Users.AsNoTracking().Where(u => senderIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id);
            var items = slice.Select(m =>
            {
                users.TryGetValue(m.UserId, out var u);
                return new GroupMessageDto(
                    m.Id,
                    m.GroupId,
                    m.UserId,
                    u?.Uid ?? 0,
                    u is null ? "已注销用户" : Display(u),
                    u?.Username ?? string.Empty,
                    u is null ? null : (string.IsNullOrEmpty(u.AvatarUrl) ? null : u.AvatarUrl),
                    m.Text,
                    m.CreatedAt,
                    m.IsDeleted,
                    m.UserId == me);
            }).ToList();

            return Results.Ok(new { items, hasMore = all.Count > 0 && slice.Count > 0 && slice[^1].Id != all[^1].Id });
        });

        // 发群消息
        app.MapPost("/api/groups/{id:guid}/messages", async (Guid id, GroupMessageCreateRequest request, HttpContext context, AppDbContext db) =>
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

            var g = await db.ChatGroups.FirstOrDefaultAsync(x => x.Id == id);
            if (g is null)
            {
                return Results.NotFound(new { error = "群组不存在。" });
            }

            var mem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (mem is null)
            {
                if (g.IsPublic || g.IsPlaza)
                {
                    mem = new GroupMember { GroupId = id, UserId = me, Role = "member", JoinedAt = DateTimeOffset.UtcNow, DoNotDisturb = g.IsPlaza };
                    db.GroupMembers.Add(mem);
                }
                else
                {
                    return Results.Json(new { error = "你不在此群中。" }, statusCode: 403);
                }
            }

            var now = DateTimeOffset.UtcNow;
            if (AccountState.IsMutedActive(user, now))
            {
                var remain = AccountState.FormatRemaining(user.MutedUntil, now);
                return Results.Json(new { error = $"你已被禁言（剩余 {remain}），暂时不能发言。" }, statusCode: 403);
            }

            if (user.OnlineRestricted)
            {
                return Results.Json(new { error = "你的在线功能已被停用，暂时不能发言。" }, statusCode: 403);
            }

            if (mem.MuteUntil is { } mutedUntil && mutedUntil > now)
            {
                return Results.Json(new { error = $"你已被禁言（剩余 {AccountState.FormatRemaining(mutedUntil, now)}），暂时不能在此群发言。" }, statusCode: 403);
            }

            var text = (request.Text ?? string.Empty).Trim();
            if (text.Length < 1 || text.Length > MaxGroupMessageLength)
            {
                return Results.BadRequest(new { error = $"消息内容需为 1~{MaxGroupMessageLength} 个字符。" });
            }

            var msg = new GroupMessage { GroupId = id, UserId = me, Text = text, CreatedAt = now };
            db.GroupMessages.Add(msg);
            mem.LastReadAt = now;
            user.LastSeenAt = now;
            await db.SaveChangesAsync();

            var items = new List<GroupMessageDto>
            {
                new(msg.Id, msg.GroupId, me, user.Uid, Display(user), user.Username,
                    string.IsNullOrEmpty(user.AvatarUrl) ? null : user.AvatarUrl,
                    msg.Text, msg.CreatedAt, false, true),
            };
            if (msg.Id != Guid.Empty)
            {
                // SaveChanges 生成 Guid 主键可能已在实体上；若为空则回查一次
            }

            return Results.Created($"/api/groups/{id}/messages", new { ok = true, items });
        });

        // 标记群已读
        app.MapPost("/api/groups/{id:guid}/read", async (Guid id, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var mem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (mem is not null)
            {
                mem.LastReadAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            return Results.Ok(new { ok = true });
        });

        // 群免打扰设置
        app.MapPost("/api/groups/{id:guid}/settings", async (Guid id, GroupSettingsRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var mem = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == id && m.UserId == me);
            if (mem is null)
            {
                return Results.NotFound(new { error = "你不在该群中。" });
            }

            mem.DoNotDisturb = request.DoNotDisturb ?? mem.DoNotDisturb;
            await db.SaveChangesAsync();
            return Results.Ok(new { ok = true, doNotDisturb = mem.DoNotDisturb });
        });

        // 逐条消息举报（私聊 / 群聊）
        app.MapPost("/api/reports/message", async (MessageReportRequest request, HttpContext context, AppDbContext db) =>
        {
            if (context.GetUserId() is not { } me)
            {
                return Results.Unauthorized();
            }

            var kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();
            if (kind != "direct" && kind != "group")
            {
                return Results.BadRequest(new { error = "举报类型无效。" });
            }

            if (request.MessageId is not { } messageId)
            {
                return Results.BadRequest(new { error = "缺少消息 ID。" });
            }

            var reason = (request.Reason ?? string.Empty).Trim();
            if (reason.Length < 2 || reason.Length > 500)
            {
                return Results.BadRequest(new { error = "举报理由需为 2~500 字的说明。" });
            }

            if (request.GroupId is { } headerGroup && headerGroup != Guid.Empty)
            {
                // 兼容旧客户端：仅作校验用
            }

            Guid targetUserId;
            Guid? groupId = null;
            string messageText;
            if (kind == "group")
            {
                var msg = await db.GroupMessages.FirstOrDefaultAsync(m => m.Id == messageId);
                if (msg is null)
                {
                    return Results.NotFound(new { error = "消息不存在。" });
                }

                if (msg.UserId == me)
                {
                    return Results.BadRequest(new { error = "不能举报自己的消息。" });
                }

                if (!await db.GroupMembers.AnyAsync(m => m.GroupId == msg.GroupId && m.UserId == me))
                {
                    return Results.Json(new { error = "你不在该群中，无法举报这条消息。" }, statusCode: 403);
                }

                targetUserId = msg.UserId;
                groupId = msg.GroupId;
                messageText = msg.Text;
            }
            else
            {
                var msg = await db.ChatMessages.FirstOrDefaultAsync(m => m.Id == messageId);
                if (msg is null)
                {
                    return Results.NotFound(new { error = "消息不存在。" });
                }

                if (msg.FromUserId == me || msg.ToUserId != me)
                {
                    return Results.BadRequest(new { error = "只能举报对方发给你的私聊消息。" });
                }

                targetUserId = msg.FromUserId;
                messageText = msg.Text;
            }

            var duplicate = await db.Reports.AnyAsync(r =>
                r.ReporterId == me && r.MessageId == messageId && r.MessageKind == kind && r.Status == "open");
            if (duplicate)
            {
                return Results.Conflict(new { error = "你已举报过这条消息，正在等待处理。" });
            }

            var report = new Report
            {
                ReporterId = me,
                TargetUserId = targetUserId,
                Category = "message",
                Description = reason,
                MessageId = messageId,
                MessageKind = kind,
                MessageText = messageText.Length > 300 ? messageText[..300] : messageText,
                GroupId = groupId,
            };
            db.Reports.Add(report);
            await db.SaveChangesAsync();
            return Results.Created("/api/reports/message", new { ok = true, id = report.Id, status = report.Status });
        });
    }

    private static string Display(User u) => string.IsNullOrEmpty(u.Nickname) ? u.Username : u.Nickname;

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max] + "…";
}

public sealed record GroupCreateRequest(string? Name, string? Description, bool? IsPublic, List<Guid>? MemberIds);
public sealed record GroupInviteRequest(List<Guid>? UserIds);
public sealed record GroupRoleRequest(string? Role);
public sealed record GroupMuteRequest(int? DurationMinutes, string? Reason);
public sealed record GroupTransferRequest(Guid? UserId);
public sealed record GroupAnnouncementRequest(string? Text);
public sealed record GroupMessageCreateRequest(string? Text);
public sealed record GroupSettingsRequest(bool? DoNotDisturb);
public sealed record MessageReportRequest(Guid? MessageId, string? Kind, string? Reason, Guid? GroupId = null);

public sealed record GroupSummaryDto(
    Guid Id,
    string Name,
    string Description,
    bool IsPlaza,
    bool IsPublic,
    Guid OwnerId,
    string OwnerName,
    int MemberCount,
    int MaxMembers,
    string? MyRole,
    bool DoNotDisturb,
    string? Announcement,
    DateTimeOffset? AnnouncementAt,
    string? LastMessageText,
    string? LastMessageSender,
    DateTimeOffset? LastMessageAt,
    int Unread,
    DateTimeOffset CreatedAt);

public sealed record GroupMemberDto(
    Guid UserId,
    int Uid,
    string Username,
    string Nickname,
    string? AvatarUrl,
    int Level,
    bool IsSupport,
    string Role,
    DateTimeOffset JoinedAt,
    DateTimeOffset? MutedUntil,
    string? MuteReason,
    string? OnlineStatus,
    DateTimeOffset? LastSeenAt);

public sealed record GroupMessageDto(
    Guid Id,
    Guid GroupId,
    Guid UserId,
    int Uid,
    string Nickname,
    string Username,
    string? AvatarUrl,
    string Text,
    DateTimeOffset CreatedAt,
    bool IsDeleted,
    bool Mine);
