using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Renci.SshNet;

namespace VsLan
{
    /// <summary>
    /// 一键导入服务器：SSH 登录 → 上传节点脚本 → 装成 systemd 服务 → 回环自检。
    /// 只用 SSH.NET，凭据不落盘。
    /// </summary>
    internal static class Deployer
    {
        public class Job
        {
            public string Host = "";
            public int Port = 22;
            public string User = "root";
            public string Password = "";      // 登录方式=密码
            public string KeyPath = "";       // 登录方式=私钥
            public string KeyPass = "";       // 私钥口令（可空）
            public string NodeName = "我的节点";
            public string Official = Profile.OfficialHost + ":" + Profile.OfficialPort;
            public int RelayPort = Profile.OfficialPort;
        }

        public class Result
        {
            public bool Ok;
            public string Message = "";
            public int Rtt = -1;
        }

        public static void RunAsync(Job job, Action<string> log, Action<Result> done)
        {
            System.Threading.Thread t = new System.Threading.Thread(delegate ()
            {
                Result r;
                try { r = Run(job, log); }
                catch (Exception e) { r = new Result(); r.Ok = false; r.Message = "部署异常：" + e.Message; }
                try { if (done != null) done(r); } catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        static Result Run(Job job, Action<string> log)
        {
            Result res = new Result();
            byte[] nodePy = Resources.NodeScript;
            byte[] deploySh = Resources.DeployScript;
            if (nodePy == null || nodePy.Length == 0) { res.Message = "客户端内缺少节点脚本（打包有问题）"; return res; }
            if (deploySh == null || deploySh.Length == 0) { res.Message = "客户端内缺少部署脚本（打包有问题）"; return res; }

            log("连接 " + job.Host + ":" + job.Port + " 用户 " + job.User + " …");
            ConnectionInfo ci = BuildConnection(job);
            ci.Timeout = TimeSpan.FromSeconds(25);

            using (SshClient ssh = new SshClient(ci))
            {
                ssh.Connect();
                log("SSH 已连接：" + ssh.ConnectionInfo.ServerVersion);

                using (SftpClient sftp = new SftpClient(ci))
                {
                    sftp.Connect();
                    Upload(sftp, nodePy, "/tmp/vslan_node.py");
                    Upload(sftp, deploySh, "/tmp/vslan_install.sh");
                    sftp.Disconnect();
                    log("节点脚本已上传");
                }

                bool isRoot = string.Equals(job.User, "root", StringComparison.OrdinalIgnoreCase);
                string prefix = "";
                if (!isRoot)
                {
                    string rc = Exec(ssh, "sudo -n true >/dev/null 2>&1; echo RC=$?", 15000);
                    if (rc.Contains("RC=0"))
                    {
                        prefix = "sudo -n ";
                        log("sudo 免密可用");
                    }
                    else if (!string.IsNullOrEmpty(job.Password))
                    {
                        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(job.Password));
                        prefix = "printf %s " + b64 + " | base64 -d | sudo -S -p '' ";
                        log("sudo 需要密码，已使用登录密码");
                    }
                    else
                    {
                        res.Message = "该用户 sudo 需要密码，请改用密码登录方式或 root";
                        return res;
                    }
                }

                string safeName = Sanitize(job.NodeName);
                string cmd = prefix + "env NODE_NAME='" + safeName + "' " +
                             "OFFICIAL='" + job.Official + "' " +
                             "PORT=" + job.RelayPort + " " +
                             "PY_SRC=/tmp/vslan_node.py " +
                             "bash /tmp/vslan_install.sh 2>&1";
                log("开始安装节点「" + safeName + "」…");
                string outp = Exec(ssh, cmd, 180000);
                foreach (string line in outp.Split('\n'))
                {
                    string l = line.Trim('\r', ' ', '\t');
                    if (l.Length > 0) log("  " + l);
                }
                if (outp.IndexOf("DEPLOY_OK", StringComparison.Ordinal) < 0)
                {
                    res.Message = "部署失败（未拿到 DEPLOY_OK），请看上面的输出";
                    return res;
                }
                log("服务已启动，正在从本机探测 UDP " + job.RelayPort + " …");
                int rtt = -1;
                for (int i = 0; i < 3 && rtt < 0; i++)
                {
                    rtt = NodePool.Ping(job.Host, job.RelayPort, 2500);
                    if (rtt < 0) System.Threading.Thread.Sleep(1200);
                }
                res.Rtt = rtt;
                res.Ok = true;
                if (rtt < 0)
                    res.Message = "已在服务器上运行，但本机探测不到 UDP " + job.RelayPort +
                                  "（多半是云厂商安全组没放行，请在控制台放行 " + job.RelayPort + "/udp）";
                else
                    res.Message = "部署成功，延迟 " + rtt + " ms";
                log(res.Message);
                return res;
            }
        }

        static ConnectionInfo BuildConnection(Job job)
        {
            if (!string.IsNullOrEmpty(job.KeyPath))
            {
                PrivateKeyFile pk = string.IsNullOrEmpty(job.KeyPass)
                    ? new PrivateKeyFile(job.KeyPath)
                    : new PrivateKeyFile(job.KeyPath, job.KeyPass);
                return new PrivateKeyConnectionInfo(job.Host, job.Port, job.User, pk);
            }
            return new PasswordConnectionInfo(job.Host, job.Port, job.User, job.Password);
        }

        static void Upload(SftpClient sftp, byte[] data, string remote)
        {
            using (MemoryStream ms = new MemoryStream(data))
            {
                sftp.UploadFile(ms, remote, true);
            }
            try { sftp.ChangePermissions(remote, 0755); } catch { }
        }

        static string Exec(SshClient ssh, string cmd, int timeoutMs)
        {
            try
            {
                SshCommand c = ssh.CreateCommand(cmd);
                c.CommandTimeout = TimeSpan.FromMilliseconds(timeoutMs);
                string s = c.Execute();
                string e = c.Error;
                if (!string.IsNullOrEmpty(e)) s = s + "\n" + e;
                return s;
            }
            catch (Exception ex) { return "ERR " + ex.Message; }
        }

        static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return "节点";
            StringBuilder sb = new StringBuilder();
            foreach (char c in s)
            {
                if (c == '\'' || c == '"' || c == '\n' || c == '\r' || c == '\\' || c == '`' || c == '$') continue;
                sb.Append(c);
                if (sb.Length >= 18) break;
            }
            string r = sb.ToString().Trim();
            return r.Length == 0 ? "节点" : r;
        }
    }
}
