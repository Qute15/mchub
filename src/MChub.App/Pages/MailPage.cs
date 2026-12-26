using System.Text.Json;

namespace MChub.App.Pages;

/// <summary>邮箱（v8.0.0）：站内邮件（收件箱 / 发件箱 / 写邮件 / 回复）+ 系统公告与我的通知。</summary>
public sealed class MailPage : PageBase
{
    private string _tab = "inbox"; // inbox | sent | compose | notices
    private int _page = 1;
    private const int PageSize = 15;
    private List<JsonElement> _items = new();
    private int _total, _unread;
    private string _myAddress = "";
    private bool _loading, _loaded;
    private string _error = "";
    private int _seq;
    private JsonElement? _detail;
    private string _detailFolder = "inbox";
    private string _draftTo = "", _draftSubject = "", _draftBody = "", _draftReplyTo = "";
    private List<JsonElement> _ann = new(), _notes = new();
    private int _noteUnread;
    private bool _notesLoaded, _notesLoading;
    private string _notesError = "";

    private static readonly Color ErrorC = Color.FromArgb(214, 64, 84);

    public MailPage(IPageHost host) : base(host) { }

    public override void OnShow(object? arg)
    {
        if (arg is string s && (s == "inbox" || s == "sent" || s == "compose" || s == "notices"))
        {
            _tab = s;
            if (s == "compose" && _draftReplyTo.Length == 0) { _draftTo = _draftTo; }
        }
        else if (arg is null) { _tab = "inbox"; }
        _detail = null;
        _page = 1;
        Rebuild();
        _ = LoadAsync();
    }

    public override void OnHide() { _seq++; }

    private static string TimeText(string iso)
    {
        if (DateTimeOffset.TryParse(iso, out var dt)) return dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return iso ?? "";
    }

    private static string ShortPreview(string body, int max = 70)
    {
        if (string.IsNullOrEmpty(body)) return "";
        var one = body.Replace("\r", " ").Replace("\n", " ").Trim();
        return one.Length <= max ? one : one.Substring(0, max) + "…";
    }

    private async Task LoadAsync()
    {
        var seq = ++_seq;
        try
        {
            if (_tab == "notices")
            {
                _notesLoading = true; _notesError = "";
                if (!_notesLoaded) Rebuild();
                List<JsonElement> ann, notes; int unread;
                try
                {
                    var a = await App.Api.SendAsync(HttpMethod.Get, "api/announcements", auth: false, timeoutMs: 12000);
                    ann = a.Arr("items");
                }
                catch (Exception) { ann = new(); }
                try
                {
                    var n = await App.Api.SendAsync(HttpMethod.Get, "api/notifications", auth: true, timeoutMs: 12000);
                    notes = n.Arr("items"); unread = n.Int("unread", 0);
                }
                catch (ApiException ex) { notes = new(); unread = 0; _notesError = ex.Message; }
                if (seq != _seq) return;
                _ann = ann; _notes = notes; _noteUnread = unread; _notesLoaded = true; _notesLoading = false;
                if (Visible) Rebuild();
                return;
            }

            _loading = true; _error = "";
            if (!_loaded) Rebuild();
            if (_tab == "compose")
            {
                if (_myAddress.Length == 0)
                {
                    try
                    {
                        var r = await App.Api.SendAsync(HttpMethod.Get, "api/mail?folder=inbox&page=1&pageSize=1", auth: true, timeoutMs: 12000);
                        if (seq == _seq) { _myAddress = r.Str("myAddress", _myAddress); _unread = r.Int("unread", _unread); }
                    }
                    catch { }
                }
                _loading = false; _loaded = true;
                if (visibleSafe(seq)) Rebuild();
                return;
            }
            var res = await App.Api.SendAsync(HttpMethod.Get, "api/mail?folder=" + _tab + "&page=" + _page + "&pageSize=" + PageSize, auth: true, timeoutMs: 12000);
            if (seq != _seq) return;
            _items = res.Arr("items");
            _total = res.Int("total", _items.Count);
            _unread = res.Int("unread", _unread);
            _myAddress = res.Str("myAddress", _myAddress);
            _loaded = true; _loading = false;
            if (Visible) Rebuild();
        }
        catch (ApiException ex)
        {
            if (seq != _seq) return;
            _loading = false; _loaded = true; _error = ex.Message;
            if (Visible) Rebuild();
        }
        catch (Exception ex)
        {
            if (seq != _seq) return;
            _loading = false; _loaded = true; _error = "加载失败：" + ex.Message;
            if (Visible) Rebuild();
        }
    }

    private bool visibleSafe(int seq) => seq == _seq && Visible;

    protected override void Build()
    {
        _y = Head("MCHUB · 邮箱", "邮箱", "MD3 站内邮箱：收件箱 / 发件箱 / 写邮件 / 回复，以及系统公告与我的通知。") + 2;

        // 标签行
        var tabs = new (string key, string label, string glyph)[]
        {
            ("inbox", "收件箱" + (_unread > 0 ? "（" + _unread + " 未读）" : ""), "mail"),
            ("sent", "发件箱", "upload"),
            ("compose", "写邮件", "edit"),
            ("notices", "系统公告与通知", "info"),
        };
        int tx = PX;
        foreach (var (key, label, glyph) in tabs)
        {
            var active = _tab == key;
            var b = Btn(label, active ? UiKind.Primary : UiKind.Secondary, 36, glyph);
            Add(b, tx, _y, b.Width, 36);
            tx += b.Width + 8;
            var k = key;
            b.Click += (_, _) =>
            {
                _tab = k; _detail = null; _page = 1;
                if (k == "compose" && _draftSubject.Length == 0) { _draftReplyTo = _draftReplyTo; }
                Rebuild();
                _ = k == "compose" && _loaded ? Task.CompletedTask : LoadAsync();
                if (k != "compose") _ = LoadAsync();
            };
        }
        _y += 36 + 14;

        if (_tab == "notices") { BuildNotices(); return; }
        if (_tab == "compose") { BuildCompose(); return; }
        if (_detail is not null) { BuildDetail(); return; }
        BuildList();
    }

    private void BuildList()
    {
        var w = PW;
        var bar = Card(PX, _y, w, 58);
        var refresh = Btn("刷新", UiKind.Secondary, 34, "refresh");
        refresh.Location = new Point(16, 12);
        refresh.Click += async (_, _) => { _loaded = false; await LoadAsync(); };
        var write = Btn("写邮件", UiKind.Primary, 34, "edit");
        write.Location = new Point(16 + refresh.Width + 8, 12);
        write.Click += (_, _) => { _tab = "compose"; _detail = null; Rebuild(); _ = LoadAsync(); };
        bar.Controls.Add(refresh);
        bar.Controls.Add(write);
        bar.Controls.Add(new Label
        {
            Text = _myAddress.Length > 0 ? "我的邮箱：" + _myAddress + "  ·  给 MD3 官方发信请填 md3-0@mchub.local" : "站内邮箱：只能与站内用户互发，给 MD3 官方发信请填 md3-0@mchub.local",
            Font = Ui.F(8.8f), ForeColor = Muted, BackColor = CardC, AutoSize = false, UseMnemonic = false,
            Location = new Point(16 + refresh.Width + 8 + write.Width + 16, 20), Size = new Size(w - (16 + refresh.Width + 8 + write.Width + 16) - 16, 20),
            AutoEllipsis = true,
        });
        _y += 58 + 12;

        if (_loading && !_loaded) { Lbl("正在加载邮件…", 10f, false, Muted, PX, _y + 4, w, 24); _y += 40; SetContentHeight(_y); return; }
        if (_error.Length > 0)
        {
            var ec = Card(PX, _y, w, 100);
            ec.Paint += (_, e) => { var p = ThemeManager.Pal; Ui.Text(e.Graphics, _error, Ui.F(10f), p.Danger, new RectangleF(20, 0, ec.Width - 40, ec.Height), StringAlignment.Center); };
            var retry = Btn("重试", UiKind.Secondary, 34, "refresh");
            Add(retry, PX + 20, _y + 72, retry.Width, 34);
            retry.Click += async (_, _) => await LoadAsync();
            _y += 100 + 14; SetContentHeight(_y); return;
        }

        if (_items.Count == 0)
        {
            var c = Card(PX, _y, w, 90);
            var emptyText = _tab == "inbox" ? "收件箱是空的。收到的站内邮件会出现在这里。" : "发件箱是空的。点击「写邮件」给好友或 MD3 官方发一封吧。";
            c.Paint += (_, e) => { var p = ThemeManager.Pal; Ui.Text(e.Graphics, emptyText, Ui.F(9.8f), p.Muted, new RectangleF(0, 0, c.Width, c.Height), StringAlignment.Center); };
            _y += 90 + 14;
        }
        else
        {
            foreach (var m in _items)
            {
                var item = m;
                var isInbox = _tab == "inbox";
                var read = item.Bool("isRead", true) || item.Str("readAt", "").Length > 0;
                var rowH = 66;
                var row = new Panel { BackColor = isInbox && !read ? ThemeManager.Pal.AccentSoft : CardC, Location = new Point(PX, _y), Size = new Size(w, rowH), Cursor = Cursors.Hand };
                row.Paint += (_, e) =>
                {
                    var p = ThemeManager.Pal; var g = e.Graphics;
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    if (isInbox && !read) { using var b = new SolidBrush(p.Accent); g.FillEllipse(b, 16, rowH / 2 - 4, 8, 8); }
                    var subject = item.Str("subject", "（无主题）");
                    Ui.Text(g, subject, Ui.F(10.2f, isInbox && !read), p.Text, new RectangleF(34, 10, row.Width - 34 - 170, 22));
                    var who = isInbox
                        ? "发件人：" + item.Str("fromName", "") + " <" + item.Str("fromAddress", "") + ">"
                        : "收件人：" + item.Str("toName", "") + " <" + item.Str("toAddress", "") + ">";
                    Ui.Text(g, who, Ui.F(8.8f), p.Muted, new RectangleF(34, 34, row.Width - 34 - 170, 20));
                    Ui.Text(g, TimeText(item.Str("createdAt", "")), Ui.F(8.6f), p.Faint, new RectangleF(row.Width - 150, 12, 134, 20), StringAlignment.Far);
                    Ui.Text(g, ShortPreview(item.Str("body", "")), Ui.F(8.6f), p.Faint, new RectangleF(row.Width - 200, 36, 184, 20), StringAlignment.Far);
                };
                row.Click += async (_, _) =>
                {
                    _detail = item; _detailFolder = _tab;
                    if (isInbox && !read)
                    {
                        try
                        {
                            await App.Api.SendAsync(HttpMethod.Post, "api/mail/" + Uri.EscapeDataString(item.Str("id", "")) + "/read", new { });
                            _unread = Math.Max(0, _unread - 1);
                        }
                        catch { }
                    }
                    if (Visible) Rebuild();
                };
                Controls.Add(row);
                row.Invalidate();
                _y += rowH + 8;
            }
        }

        // 分页
        var totalPages = Math.Max(1, (int)Math.Ceiling(_total / (double)PageSize));
        if (_total > PageSize)
        {
            int px = PX;
            var prev = Btn("上一页", UiKind.Secondary, 34, "left");
            prev.Enabled = _page > 1;
            Add(prev, px, _y, prev.Width, 34);
            px += prev.Width + 8;
            prev.Click += async (_, _) => { if (_page > 1) { _page--; await LoadAsync(); } };
            var next = Btn("下一页", UiKind.Secondary, 34, "right");
            next.Enabled = _page < totalPages;
            Add(next, px, _y, next.Width, 34);
            px += next.Width + 12;
            next.Click += async (_, _) => { if (_page < totalPages) { _page++; await LoadAsync(); } };
            Lbl("第 " + _page + " / " + totalPages + " 页 · 共 " + _total + " 封", 9f, false, Muted, px, _y + 8, 260, 22);
            _y += 34 + 14;
        }
        SetContentHeight(_y);
    }

    private void BuildDetail()
    {
        var w = PW;
        var m = _detail!.Value;
        var isInbox = _detailFolder == "inbox";
        var subject = m.Str("subject", "（无主题）");
        var body = m.Str("body", "");
        var cH = 392;
        var c = Card(PX, _y, w, cH);
        c.Controls.Add(new Label { Text = subject, Font = Ui.F(14f, true), ForeColor = TextC, BackColor = CardC, AutoSize = false, UseMnemonic = false, Location = new Point(24, 18), Size = new Size(w - 48, 30) });
        var meta = (isInbox ? "发件人：" + m.Str("fromName", "") + " <" + m.Str("fromAddress", "") + ">"
                            : "收件人：" + m.Str("toName", "") + " <" + m.Str("toAddress", "") + ">")
                   + "  ·  " + TimeText(m.Str("createdAt", ""))
                   + (m.Str("readAt", "").Length > 0 ? "  ·  已读 " + TimeText(m.Str("readAt", "")) : "");
        c.Controls.Add(new Label { Text = meta, Font = Ui.F(8.9f), ForeColor = Muted, BackColor = CardC, AutoSize = false, UseMnemonic = false, AutoEllipsis = true, Location = new Point(24, 52), Size = new Size(w - 48, 22) });
        var bodyBox = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None,
            BackColor = ThemeManager.Pal.CardAlt, ForeColor = ThemeManager.Pal.Text, Font = Ui.F(9.8f),
            Location = new Point(16, 84), Size = new Size(w - 32, cH - 84 - 74), TabStop = false, Text = body,
        };
        c.Controls.Add(bodyBox);
        _y += cH + 12;

        int bx = PX;
        var back = Btn("返回列表", UiKind.Secondary, 36, "left");
        Add(back, bx, _y, back.Width, 36);
        bx += back.Width + 8;
        back.Click += async (_, _) => { _detail = null; await LoadAsync(); };

        if (isInbox && m.Bool("canReply", true) && m.Str("fromAddress", "").Length > 0)
        {
            var reply = Btn("回复", UiKind.Primary, 36, "mail");
            Add(reply, bx, _y, reply.Width, 36);
            bx += reply.Width + 8;
            reply.Click += (_, _) =>
            {
                _draftTo = m.Str("fromAddress", "");
                var s = m.Str("subject", "");
                _draftSubject = s.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? s : "Re: " + s;
                _draftBody = "\n\n\n—— 原邮件 ——\n" + body;
                _draftReplyTo = m.Str("id", "");
                _tab = "compose"; _detail = null;
                Rebuild();
                _ = LoadAsync();
            };
        }

        var del = Btn("删除", UiKind.Danger, 36, "delete");
        Add(del, bx, _y, del.Width, 36);
        del.Click += async (_, _) =>
        {
            if (!Host.Confirm("删除邮件", "确定删除这封邮件吗？删除后不可恢复。", "删除", true)) return;
            try
            {
                await App.Api.SendAsync(HttpMethod.Delete, "api/mail/" + Uri.EscapeDataString(m.Str("id", "")));
                Toast("邮件已删除。", "success");
                _detail = null;
                await LoadAsync();
            }
            catch (ApiException ex) { Toast(ex.Message, "error"); }
            catch (Exception ex) { Toast("删除失败：" + ex.Message, "error"); }
        };
        _y += 36 + 16;
        SetContentHeight(_y);
    }

    private void BuildCompose()
    {
        var w = PW;
        var cH = 480;
        var c = Card(PX, _y, w, cH);
        var hint = _myAddress.Length > 0 ? "我的邮箱：" + _myAddress : "我的邮箱：（加载中…）";
        c.Controls.Add(new Label { Text = hint + "   ·   收件人可填 md3-<UID>@mchub.local、UID 数字，或 md3-0@mchub.local（MD3 官方）", Font = Ui.F(8.8f), ForeColor = Muted, BackColor = CardC, AutoSize = false, UseMnemonic = false, Location = new Point(20, 14), Size = new Size(w - 40, 20) });

        c.Controls.Add(new Label { Text = "收件人", Font = Ui.F(9.2f, true), ForeColor = TextC, BackColor = CardC, AutoSize = false, UseMnemonic = false, Location = new Point(20, 44), Size = new Size(80, 20) });
        var to = new UiInput("收件人邮箱，如 md3-123@mchub.local", 38, false, w - 40) { Location = new Point(20, 66), Size = new Size(w - 40, 38) };
        to.Value = _draftTo;
        to.ValueChanged += (_, _) => _draftTo = to.Value;
        c.Controls.Add(to);

        c.Controls.Add(new Label { Text = "主题", Font = Ui.F(9.2f, true), ForeColor = TextC, BackColor = CardC, AutoSize = false, UseMnemonic = false, Location = new Point(20, 114), Size = new Size(80, 20) });
        var subj = new UiInput("邮件主题（1~100 字）", 38, false, w - 40) { Location = new Point(20, 136), Size = new Size(w - 40, 38) };
        subj.Value = _draftSubject;
        subj.ValueChanged += (_, _) => _draftSubject = subj.Value;
        c.Controls.Add(subj);

        c.Controls.Add(new Label { Text = "正文", Font = Ui.F(9.2f, true), ForeColor = TextC, BackColor = CardC, AutoSize = false, UseMnemonic = false, Location = new Point(20, 184), Size = new Size(80, 20) });
        var body = new UiInput("写点什么吧（1~4000 字）…", 200, false, w - 40, true) { Location = new Point(20, 206), Size = new Size(w - 40, 200) };
        body.Value = _draftBody;
        body.ValueChanged += (_, _) => _draftBody = body.Value;
        c.Controls.Add(body);

        _y += cH + 12;
        int bx = PX;
        var send = Btn("发送", UiKind.Primary, 38, "mail");
        Add(send, bx, _y, send.Width, 38);
        bx += send.Width + 8;
        send.Click += async (_, _) =>
        {
            var t = _draftTo.Trim(); var s = _draftSubject.Trim(); var b = _draftBody.Trim();
            if (t.Length == 0) { Toast("请填写收件人。", "warn"); return; }
            if (s.Length == 0) { Toast("请填写邮件主题。", "warn"); return; }
            if (b.Length == 0) { Toast("请填写邮件正文。", "warn"); return; }
            send.Enabled = false;
            try
            {
                await App.Api.SendAsync(HttpMethod.Post, "api/mail", new { to = t, subject = s, body = b, replyToId = _draftReplyTo.Length > 0 ? _draftReplyTo : null });
                Toast("邮件已发送。", "success");
                _draftTo = ""; _draftSubject = ""; _draftBody = ""; _draftReplyTo = "";
                _tab = "sent"; _page = 1; _loaded = false; _items.Clear(); _total = 0;
                Rebuild();
                await LoadAsync();
            }
            catch (ApiException ex) { send.Enabled = true; Toast(ex.Message, "error"); }
            catch (Exception ex) { send.Enabled = true; Toast("发送失败：" + ex.Message, "error"); }
        };
        var clear = Btn("清空", UiKind.Ghost, 38);
        Add(clear, bx, _y, clear.Width, 38);
        clear.Click += (_, _) => { _draftTo = ""; _draftSubject = ""; _draftBody = ""; _draftReplyTo = ""; Rebuild(); };
        bx += clear.Width + 8;
        var back = Btn("返回收件箱", UiKind.Secondary, 38, "left");
        Add(back, bx, _y, back.Width, 38);
        back.Click += (_, _) => { _tab = "inbox"; _detail = null; _page = 1; Rebuild(); _ = LoadAsync(); };
        _y += 38 + 16;
        SetContentHeight(_y);
    }

    private void BuildNotices()
    {
        var w = PW;
        var bar = Card(PX, _y, w, 56);
        var refresh = Btn("刷新", UiKind.Secondary, 34, "refresh");
        refresh.Location = new Point(16, 11);
        refresh.Click += async (_, _) => { _notesLoaded = false; await LoadAsync(); };
        bar.Controls.Add(refresh);
        if (App.User is not null && _noteUnread > 0)
        {
            var readAll = Btn("全部标为已读", UiKind.Secondary, 34, "check");
            readAll.Location = new Point(16 + refresh.Width + 8, 11);
            readAll.Click += async (_, _) =>
            {
                try { await App.Api.SendAsync(HttpMethod.Post, "api/notifications/read", new { }); await LoadAsync(); }
                catch (Exception ex) { Toast("操作失败：" + ex.Message, "error"); }
            };
            bar.Controls.Add(readAll);
        }
        bar.Controls.Add(new Label
        {
            Text = App.User is null ? "登录后查看「我的通知」" : "未读通知 " + _noteUnread + " 条",
            Font = Ui.F(9f), ForeColor = Muted, BackColor = CardC, AutoSize = false, UseMnemonic = false,
            Location = new Point(16 + refresh.Width + 150, 18), Size = new Size(320, 20),
        });
        _y += 56 + 12;

        if (_notesLoading && !_notesLoaded) { Lbl("正在加载公告与通知…", 10f, false, Muted, PX, _y + 4, w, 24); _y += 40; SetContentHeight(_y); return; }

        // 系统公告
        Lbl("系统公告", 10.5f, true, TextC, PX, _y, w, 24);
        _y += 28;
        if (_ann.Count == 0)
        {
            var c = Card(PX, _y, w, 64);
            c.Paint += (_, e) => { var p = ThemeManager.Pal; Ui.Text(e.Graphics, "暂无系统公告。", Ui.F(9.6f), p.Muted, new RectangleF(0, 0, c.Width, c.Height), StringAlignment.Center); };
            _y += 64 + 10;
        }
        else
        {
            foreach (var a in _ann)
            {
                var bodyLines = (a.Str("body", "")).Split('\n');
                var bh = 62 + Math.Max(1, bodyLines.Length) * 20 + 10;
                var c = Card(PX, _y, w, bh);
                c.Paint += (_, e) =>
                {
                    var p = ThemeManager.Pal; var g = e.Graphics;
                    Ui.Text(g, a.Str("title", ""), Ui.F(10.6f, true), p.Text, new RectangleF(20, 12, c.Width - 220, 24));
                    Ui.Text(g, a.Str("createdByName", "") + "  ·  " + TimeText(a.Str("createdAt", "")), Ui.F(8.6f), p.Faint, new RectangleF(c.Width - 220, 14, 200, 20), StringAlignment.Far);
                    var yy = 44f;
                    foreach (var ln in bodyLines) { Ui.Text(g, ln, Ui.F(9.5f), p.Text, new RectangleF(20, yy, c.Width - 40, 20)); yy += 20; }
                };
                _y += bh + 10;
            }
        }

        // 我的通知
        Lbl("我的通知", 10.5f, true, TextC, PX, _y, w, 24);
        _y += 28;
        if (App.User is null)
        {
            var c = Card(PX, _y, w, 70);
            c.Paint += (_, e) => { var p = ThemeManager.Pal; Ui.Text(e.Graphics, "登录后查看你的通知（举报处理结果、投稿审核结果、处罚通知等）。", Ui.F(9.6f), p.Muted, new RectangleF(0, 0, c.Width, c.Height), StringAlignment.Center); };
            _y += 70 + 10;
        }
        else if (_notesError.Length > 0 && _notes.Count == 0)
        {
            var c = Card(PX, _y, w, 70);
            c.Paint += (_, e) => { var p = ThemeManager.Pal; Ui.Text(e.Graphics, _notesError, Ui.F(9.6f), p.Danger, new RectangleF(0, 0, c.Width, c.Height), StringAlignment.Center); };
            _y += 70 + 10;
        }
        else if (_notes.Count == 0)
        {
            var c = Card(PX, _y, w, 64);
            c.Paint += (_, e) => { var p = ThemeManager.Pal; Ui.Text(e.Graphics, "暂无通知。", Ui.F(9.6f), p.Muted, new RectangleF(0, 0, c.Width, c.Height), StringAlignment.Center); };
            _y += 64 + 10;
        }
        else
        {
            foreach (var n in _notes)
            {
                var item = n;
                var unread = item.Str("readAt", "").Length == 0;
                var lines = (item.Str("body", "")).Split('\n');
                var nh = 58 + Math.Max(1, lines.Length) * 20 + 10;
                var c = Card(PX, _y, w, nh);
                if (unread) { try { c.Fill = ThemeManager.Pal.AccentSoft; c.BackColor = ThemeManager.Pal.AccentSoft; } catch { } }
                c.Paint += (_, e) =>
                {
                    var p = ThemeManager.Pal; var g = e.Graphics;
                    var back = unread ? p.AccentSoft : p.Card;
                    Ui.Text(g, (unread ? "● " : "") + item.Str("title", ""), Ui.F(10.4f, true), p.Text, new RectangleF(20, 12, c.Width - 220, 24));
                    Ui.Text(g, TimeText(item.Str("createdAt", "")), Ui.F(8.6f), p.Faint, new RectangleF(c.Width - 200, 14, 180, 20), StringAlignment.Far);
                    var yy = 42f;
                    foreach (var ln in lines) { Ui.Text(g, ln, Ui.F(9.4f), p.Text, new RectangleF(20, yy, c.Width - 40, 20)); yy += 20; }
                };
                if (unread)
                {
                    var rid = item.Str("id", "");
                    var rbtn = Btn("标为已读", UiKind.Ghost, 30, "check", 94);
                    rbtn.Location = new Point(w - rbtn.Width - 14, 10);
                    rbtn.Click += async (_, _) =>
                    {
                        try
                        {
                            await App.Api.SendAsync(HttpMethod.Post, "api/notifications/read", new { ids = new[] { rid } });
                            await LoadAsync();
                        }
                        catch (Exception ex) { Toast("操作失败：" + ex.Message, "error"); }
                    };
                    c.Controls.Add(rbtn);
                    rbtn.BringToFront();
                }
                _y += nh + 10;
            }
        }
        _y += 6;
        SetContentHeight(_y);
    }
}
