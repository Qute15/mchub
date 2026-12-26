using System.Text.Json;

namespace MChub.App.Pages;

/// <summary>《MD3 MChub 社区规则》与《MD3 MChub 隐私协议》：首次登录/注册必须阅读并勾选同意；也可随时查看。</summary>
public sealed class RulesDialog : Form
{
    private bool _accepted;

    private RulesDialog(string title, string bodyText, bool requireAccept)
    {
        Text = "MChub · 社区规则与隐私协议";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        BackColor = Color.White;
        Font = Ui.F(9.6f);
        ClientSize = new Size(860, 680);

        var head = new Label
        {
            Text = title,
            Font = Ui.F(15f, true),
            ForeColor = Color.FromArgb(22, 32, 58),
            AutoSize = false,
            Location = new Point(28, 18),
            Size = new Size(800, 36),
            UseMnemonic = false,
        };
        var sub = new Label
        {
            Text = requireAccept ? "首次登录需要阅读并同意以下两份文件，勾选后才能继续使用 MChub。" : "《MD3 MChub 社区规则》与《MD3 MChub 隐私协议》全文。",
            Font = Ui.F(9.2f),
            ForeColor = Color.FromArgb(100, 112, 136),
            AutoSize = false,
            Location = new Point(28, 56),
            Size = new Size(800, 22),
            UseMnemonic = false,
        };
        var body = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            BackColor = Color.FromArgb(247, 249, 253),
            ForeColor = Color.FromArgb(34, 42, 60),
            Font = Ui.F(9.4f),
            BorderStyle = BorderStyle.FixedSingle,
            Location = new Point(28, 88),
            Size = new Size(804, 506),
            Text = bodyText,
            TabStop = false,
        };
        var agree = new CheckBox
        {
            Text = "我已阅读并同意《MD3 MChub 社区规则》与《MD3 MChub 隐私协议》",
            Font = Ui.F(9.8f, true),
            ForeColor = Color.FromArgb(22, 32, 58),
            AutoSize = false,
            Location = new Point(28, 606),
            Size = new Size(600, 28),
            Visible = requireAccept,
        };
        var ok = new Button
        {
            Text = requireAccept ? "同意并继续" : "关闭",
            Font = Ui.F(9.8f, true),
            BackColor = Color.FromArgb(58, 110, 255),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Location = new Point(700, 618),
            Size = new Size(132, 40),
            Cursor = Cursors.Hand,
            Enabled = !requireAccept,
        };
        ok.FlatAppearance.BorderSize = 0;
        var cancel = new Button
        {
            Text = "暂不同意",
            Font = Ui.F(9.6f),
            BackColor = Color.White,
            ForeColor = Color.FromArgb(90, 100, 120),
            FlatStyle = FlatStyle.Flat,
            Location = new Point(604, 618),
            Size = new Size(88, 40),
            Cursor = Cursors.Hand,
            Visible = requireAccept,
        };
        cancel.FlatAppearance.BorderColor = Color.FromArgb(214, 222, 236);

        agree.CheckedChanged += (_, _) => ok.Enabled = agree.Checked;
        ok.Click += (_, _) =>
        {
            if (requireAccept && !agree.Checked) return;
            _accepted = true;
            DialogResult = DialogResult.OK;
            Close();
        };
        cancel.Click += (_, _) =>
        {
            _accepted = false;
            DialogResult = DialogResult.Cancel;
            Close();
        };
        FormClosing += (_, e) =>
        {
            if (requireAccept && !_accepted && DialogResult != DialogResult.OK) { /* 保持未同意状态 */ }
        };
        AcceptButton = ok;
        Controls.AddRange(new Control[] { head, sub, body, agree, cancel, ok });
    }

    /// <summary>返回 true 表示用户已阅读并同意（尚未同意时返回 false）。</summary>
    public static bool Show(IWin32Window owner, JsonElement legal, bool requireAccept)
    {
        var rulesTitle = legal.Str("rulesTitle", "MD3 MChub 社区规则");
        var privacyTitle = legal.Str("privacyTitle", "MD3 MChub 隐私协议");
        var version = legal.Str("version", "");
        var rules = legal.Str("rules", "");
        var privacy = legal.Str("privacy", "");
        var text = rules + "\r\n\r\n" + new string('─', 30) + "\r\n\r\n" + privacy;
        using var dlg = new RulesDialog(rulesTitle + " · " + privacyTitle + (version.Length > 0 ? "（" + version + " 版）" : ""), text, requireAccept);
        return dlg.ShowDialog(owner) == DialogResult.OK && dlg._accepted;
    }
}
