using System;
using System.Drawing;
using System.Windows.Forms;

namespace VsLan
{
    /// <summary>一键导入服务器：填登录方式，点确定就 SSH 上去把节点装好</summary>
    internal class ImportServerForm : Form
    {
        public string Host = "";
        public string NodeName = "";

        AntdUI.Input txtHost, txtPort, txtUser, txtPwd, txtKey, txtKeyPass, txtName;
        RadioButton rbPwd, rbKey;
        AntdUI.Label lblStatus;
        AntdUI.Input txtLog;
        AntdUI.Button btnGo, btnCancel;

        public ImportServerForm()
        {
            try { Icon = Resources.AppIcon; } catch { }
            Text = "一键导入服务器";
            ClientSize = new Size(640, 560);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            BackColor = Color.White;
            Font = Style.FontUI;

            Controls.Add(Style.Label("把你自己的云服务器变成联机节点", 22, 14, Style.Text,
                new Font("Microsoft YaHei", 12F, FontStyle.Bold)));
            Controls.Add(Style.Label("需要 Ubuntu/Debian，root 或能 sudo 的账号；只需填一次，之后自动部署。",
                24, 44, Style.Muted, Style.FontSmall));

            int y = 76;
            Controls.Add(Style.Label("服务器地址", 24, y + 6, Style.Text, Style.FontUI));
            txtHost = Style.Box(120, y, 210, 28);
            txtHost.Text = "";
            Controls.Add(txtHost);

            Controls.Add(Style.Label("SSH 端口", 350, y + 6, Style.Text, Style.FontUI));
            txtPort = Style.Box(430, y, 70, 28);
            txtPort.Text = "22";
            Controls.Add(txtPort);

            y += 40;
            Controls.Add(Style.Label("登录用户", 24, y + 6, Style.Text, Style.FontUI));
            txtUser = Style.Box(120, y, 210, 28);
            txtUser.Text = "root";
            Controls.Add(txtUser);
            Controls.Add(Style.Label("（root 或可 sudo 的账号，如 ubuntu）", 340, y + 6, Style.Muted, Style.FontSmall));

            y += 44;
            rbPwd = new RadioButton();
            rbPwd.Text = "用密码登录";
            rbPwd.Location = new Point(24, y);
            rbPwd.AutoSize = true;
            rbPwd.Checked = true;
            rbPwd.CheckedChanged += delegate { SyncMode(); };
            Controls.Add(rbPwd);

            rbKey = new RadioButton();
            rbKey.Text = "用私钥登录";
            rbKey.Location = new Point(150, y);
            rbKey.AutoSize = true;
            Controls.Add(rbKey);

            y += 30;
            txtPwd = Style.Box(120, y, 300, 28);
            txtPwd.PasswordChar = '●';
            Controls.Add(txtPwd);
            Controls.Add(Style.Label("密码", 24, y + 6, Style.Text, Style.FontUI));

            y += 38;
            txtKey = Style.Box(120, y, 300, 28);
            Controls.Add(txtKey);
            Controls.Add(Style.Label("私钥文件", 24, y + 6, Style.Text, Style.FontUI));
            AntdUI.Button browse = Style.Ghost("浏览…", 428, y, 70, 28);
            browse.Click += delegate
            {
                using (OpenFileDialog ofd = new OpenFileDialog())
                {
                    ofd.Filter = "私钥文件 (*.pem;*.key;*)|*.pem;*.key;*|所有文件 (*.*)|*.*";
                    if (ofd.ShowDialog(this) == DialogResult.OK) txtKey.Text = ofd.FileName;
                }
            };
            Controls.Add(browse);

            y += 38;
            Controls.Add(Style.Label("私钥口令", 24, y + 6, Style.Text, Style.FontUI));
            txtKeyPass = Style.Box(120, y, 200, 28);
            txtKeyPass.PasswordChar = '●';
            Controls.Add(txtKeyPass);
            Controls.Add(Style.Label("（没有就留空）", 328, y + 6, Style.Muted, Style.FontSmall));

            y += 40;
            Controls.Add(Style.Label("节点名称", 24, y + 6, Style.Text, Style.FontUI));
            txtName = Style.Box(120, y, 240, 28);
            txtName.Text = "我的节点";
            Controls.Add(txtName);
            Controls.Add(Style.Label("（会显示在服务器列表里）", 368, y + 6, Style.Muted, Style.FontSmall));

            lblStatus = Style.Label("填写后点「开始部署」，大约 20 秒", 24, y + 40, Style.Muted, Style.FontUI);
            Controls.Add(lblStatus);

            txtLog = new AntdUI.Input();
            txtLog.Location = new Point(24, y + 66);
            txtLog.Size = new Size(592, 120);
            txtLog.Multiline = true;
            txtLog.ReadOnly = true;
            txtLog.Multiline = true;
            txtLog.BackColor = Color.FromArgb(248, 250, 252);
            txtLog.Font = new Font("Consolas", 8.5F);
            Controls.Add(txtLog);

            btnGo = Style.Primary("开始部署", 24, 500, 150, 40);
            btnGo.Click += delegate { Go(); };
            Controls.Add(btnGo);

            btnCancel = Style.Ghost("取消", 190, 500, 110, 40);
            btnCancel.Click += delegate { Close(); };
            Controls.Add(btnCancel);

            SyncMode();
        }

        void SyncMode()
        {
            txtPwd.Enabled = rbPwd.Checked;
            txtKey.Enabled = !rbPwd.Checked;
            txtKeyPass.Enabled = !rbPwd.Checked;
        }

        void Log(string s)
        {
            try
            {
                txtLog.AppendText(s + "\r\n");
            }
            catch { }
        }

        void Ui(Action a)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        void Go()
        {
            Host = txtHost.Text.Trim();
            if (Host.Length == 0) { MessageBox.Show(this, "请填写服务器地址（IP 或域名）"); return; }
            int port;
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port <= 0) port = 22;
            string user = txtUser.Text.Trim();
            if (user.Length == 0) { MessageBox.Show(this, "请填写登录用户"); return; }
            string name = txtName.Text.Trim();
            if (name.Length == 0) name = Host;

            if (rbPwd.Checked && txtPwd.Text.Length == 0)
            {
                MessageBox.Show(this, "请填写密码，或者改用私钥登录");
                return;
            }
            if (!rbPwd.Checked && txtKey.Text.Trim().Length == 0)
            {
                MessageBox.Show(this, "请选择私钥文件");
                return;
            }

            Deployer.Job job = new Deployer.Job();
            job.Host = Host;
            job.Port = port;
            job.User = user;
            if (rbPwd.Checked) job.Password = txtPwd.Text;
            else { job.KeyPath = txtKey.Text.Trim(); job.KeyPass = txtKeyPass.Text; }
            job.NodeName = name;

            btnGo.Enabled = false;
            btnCancel.Enabled = false;
            txtLog.Clear();
            lblStatus.Text = "正在部署，请稍等…";
            lblStatus.ForeColor = Style.Warn;

            Deployer.RunAsync(job,
                delegate (string s) { Ui(delegate () { Log(s); }); },
                delegate (Deployer.Result r)
                {
                    Ui(delegate ()
                    {
                        if (r.Ok)
                        {
                            lblStatus.Text = r.Message;
                            lblStatus.ForeColor = r.Rtt >= 0 ? Style.Ok : Style.Warn;
                            NodeName = name;
                            DialogResult = DialogResult.OK;
                            Close();
                        }
                        else
                        {
                            lblStatus.Text = r.Message;
                            lblStatus.ForeColor = Style.Bad;
                            Log(r.Message);
                            btnGo.Enabled = true;
                            btnCancel.Enabled = true;
                        }
                    });
                });
        }
    }
}
