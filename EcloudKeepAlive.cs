using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

namespace EcloudKeepAlive
{
    internal static class Program
    {
        private const string AppName = "移动云电脑保活";
        private const string RegisterStartupTaskArgument = "--register-startup-task";
        private const string UnregisterStartupTaskArgument = "--unregister-startup-task";

        [STAThread]
        private static void Main()
        {
            if (HasArgument("--apply-update"))
            {
                try
                {
                    UpdateInstaller.RunHelper(ArgumentValue("--apply-update"), target =>
                    {
                        string error;
                        if (!MainForm.RegisterWindowsStartupTask(out error, target)) throw new InvalidOperationException(error);
                    });
                }
                catch (Exception ex)
                {
                    Environment.ExitCode = 1;
                    UpdateInstaller.ReportHelperError(ArgumentValue("--apply-update"), ex.Message);
                    MessageBox.Show("在线更新未完成：\r\n" + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            if (HasArgument(RegisterStartupTaskArgument))
            {
                string errorMessage;
                var success = MainForm.RegisterWindowsStartupTask(out errorMessage);
                if (!success)
                {
                    MessageBox.Show(errorMessage, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                Environment.ExitCode = success ? 0 : 1;
                return;
            }

            if (HasArgument(UnregisterStartupTaskArgument))
            {
                string errorMessage;
                var success = MainForm.UnregisterWindowsStartupTask(out errorMessage);
                if (!success)
                {
                    MessageBox.Show(errorMessage, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                Environment.ExitCode = success ? 0 : 1;
                return;
            }

            bool boot = HasArgument("--boot");
            using var instance = TryLock(boot ? "boot" : "desktop");
            if (instance == null)
            {
                if (!boot && !HasArgument("--startup"))
                    MessageBox.Show("移动云电脑保活工具已经在运行。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (boot)
            {
                if (DesktopRunning()) return;
                using var worker = new MainForm(true);
                Application.Run();
                return;
            }

            // Hold the desktop lock while the background loop releases its client.
            for (int i = 0; i < 100; i++)
            {
                if (!Locked("boot"))
                {
                    Application.Run(new MainForm(false));
                    return;
                }
                System.Threading.Thread.Sleep(100);
            }
            MessageBox.Show("后台保活尚未退出，请稍后重新打开。", AppName);
            Environment.ExitCode = 1;
        }

        internal static bool DesktopRunning() => Locked("desktop");

        private static bool Locked(string name)
        {
            using var probe = TryLock(name);
            return probe == null;
        }

        private static FileStream TryLock(string name)
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EcloudKeepAlive");
            Directory.CreateDirectory(directory);
            try { return File.Open(Path.Combine(directory, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 32) { return null; }
        }

        internal static bool HasArgument(string expected)
        {
            foreach (var argument in Environment.GetCommandLineArgs())
            {
                if (string.Equals(argument, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static string ArgumentValue(string name)
        {
            var arguments = Environment.GetCommandLineArgs();
            for (var i = 1; i + 1 < arguments.Length; i++)
                if (string.Equals(arguments[i], name, StringComparison.OrdinalIgnoreCase)) return arguments[i + 1];
            return null;
        }
    }

    internal sealed class MainForm : Form
    {
        private const string DefaultClientPath = @"C:\Program Files (x86)\ecloud\CloudComputer\Ecloud Cloud Computer Application.exe";
        private const string LegacyRunKeyName = "EcloudKeepAlive";
        private const string BootTaskName = "EcloudKeepAlive.Boot";
        private const string StartupTaskName = "EcloudKeepAlive.UnattendedStartup";
        private const string RegisterStartupTaskArgument = "--register-startup-task";
        private const string UnregisterStartupTaskArgument = "--unregister-startup-task";
        private const string StartupArgument = "--startup";
        private const int UserInfoLevelPassword = 1003;
        private const DataProtectionScope PasswordProtectionScope = DataProtectionScope.LocalMachine;
        private const int TaskActionExec = 0;
        private const int TaskCreateOrUpdate = 6;
        private const int TaskLogonInteractiveToken = 3;
        private const int TaskRunLevelHighest = 1;
        private const int TaskTriggerLogon = 9;

        private readonly Timer timer = new Timer();
        private readonly KeepAliveSchedule schedule = new KeepAliveSchedule();
        private readonly Dictionary<Timer, Process> pendingClientKills = new Dictionary<Timer, Process>();
        private readonly NotifyIcon trayIcon = new NotifyIcon();
        private readonly string settingsPath;

        private TextBox clientPathTextBox;
        private NumericUpDown intervalNumeric;
        private CheckBox startWithWindowsCheckBox;
        private CheckBox autoStartFrpcCheckBox;
        private CheckBox autoKillClientCheckBox;
        private CheckBox autoChangePasswordCheckBox;
        private NumericUpDown killClientDelayNumeric;
        private TextBox frpDirectoryTextBox;
        private TextBox newPasswordTextBox;
        private Button passwordVisibilityButton;
        private Label statusLabel;
        private Button startButton;
        private Button stopButton;
        private TabControl mainTabs;
        private TabPage updatePage;
        private Button checkUpdateButton;
        private Button installUpdateButton;
        private Button cancelUpdateButton;
        private Label updateStatusLabel;
        private TextBox releaseNotesTextBox;
        private ReleaseUpdateInfo availableUpdate;
        private CancellationTokenSource updateCancellation;
        private bool isAttemptRunning;
        private bool settingsReadFailed;
        private string lastStatusMessage = "未启动";
        private bool reallyExit;
        private bool loadingSettings;
        private bool newPasswordVisible;
        private string lastFrpStatus = "未启用";
        private string lastPasswordChangeStatus = "未启用";
        private string lastStartupTaskStatus = "未注册";
        private string lastClientKillStatus = "未启用";

        [StructLayout(LayoutKind.Sequential)]
        private struct UserInfo1003
        {
            public IntPtr Password;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetUserSetInfo(
            string serverName,
            string userName,
            int level,
            ref UserInfo1003 userInfo,
            out int parameterError);

        private readonly bool background;

        public MainForm(bool background)
        {
            this.background = background;
            settingsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "EcloudKeepAlive",
                "settings.ini");

            Text = "移动云电脑保活";
            StartPosition = FormStartPosition.CenterScreen;
            Width = 560;
            Height = 520;
            MinimumSize = new Size(560, 520);
            Icon = SystemIcons.Application;

            BuildUi();
            LoadSettings();
            if (!background) ConfigureTrayIcon();

            timer.Interval = 1000;
            timer.Tick += OnTimerTick;
            WriteLog(background ? "开机后台保活启动" : "程序启动，命令行启动模式：" + IsStartedFromWindowsStartup());
            RunStartupTasks();

            Shown += delegate
            {
                var readyPath = Program.ArgumentValue("--update-ready");
                if (readyPath == null) return;
                try { UpdateInstaller.SignalReady(readyPath); }
                catch (Exception ex) { WriteLog("更新启动确认失败：" + ex.Message); }
            };

            if (background || IsStartedFromWindowsStartup() || Program.HasArgument("--resume-keepalive"))
            {
                StartKeepAlive(false);
            }
            else
            {
                UpdateStatus("未启动，请点击“立即保活”或“开始保活”。");
            }
        }

        private void BuildUi()
        {
            Font = new Font("Microsoft YaHei UI", 9F);
            BackColor = Color.FromArgb(246, 248, 251);

            var shell = new TableLayoutPanel();
            shell.Dock = DockStyle.Fill;
            shell.Padding = new Padding(14);
            shell.ColumnCount = 1;
            shell.RowCount = 2;
            shell.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            shell.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            shell.BackColor = BackColor;
            Controls.Add(shell);

            var header = new TableLayoutPanel();
            header.Dock = DockStyle.Fill;
            header.ColumnCount = 2;
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            header.BackColor = BackColor;
            shell.Controls.Add(header, 0, 0);

            var titlePanel = new FlowLayoutPanel();
            titlePanel.Dock = DockStyle.Fill;
            titlePanel.FlowDirection = FlowDirection.TopDown;
            titlePanel.WrapContents = false;
            titlePanel.BackColor = BackColor;
            header.Controls.Add(titlePanel, 0, 0);

            titlePanel.Controls.Add(new Label
            {
                Text = "移动云电脑保活",
                AutoSize = true,
                Font = new Font(Font.FontFamily, 15F, FontStyle.Bold),
                ForeColor = Color.FromArgb(24, 35, 53),
                Margin = new Padding(0, 4, 0, 0)
            });
            titlePanel.Controls.Add(new Label
            {
                Text = "定时连接、FRP 启动和开机自启集中管理",
                AutoSize = true,
                ForeColor = Color.FromArgb(93, 106, 126),
                Margin = new Padding(1, 2, 0, 0)
            });

            var statusPill = new Label
            {
                Text = "托盘运行",
                Dock = DockStyle.Top,
                Height = 28,
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.FromArgb(226, 241, 255),
                ForeColor = Color.FromArgb(24, 93, 158),
                Margin = new Padding(0, 10, 0, 0)
            };
            header.Controls.Add(statusPill, 1, 0);

            var tabs = new TabControl();
            mainTabs = tabs;
            tabs.Dock = DockStyle.Fill;
            tabs.Font = new Font(Font.FontFamily, 9F);
            shell.Controls.Add(tabs, 0, 1);

            var keepAlivePage = CreateTabPage("保活");
            var startupPage = CreateTabPage("启动项");
            var statusPage = CreateTabPage("状态");
            updatePage = CreateTabPage("更新");
            tabs.TabPages.Add(keepAlivePage);
            tabs.TabPages.Add(startupPage);
            tabs.TabPages.Add(statusPage);
            tabs.TabPages.Add(updatePage);

            BuildKeepAlivePage(keepAlivePage);
            BuildStartupPage(startupPage);
            BuildStatusPage(statusPage);
            BuildUpdatePage(updatePage);
        }

        private void BuildUpdatePage(TabPage page)
        {
            var root = CreatePageLayout(2);
            page.Controls.Add(root);
            var card = CreateCard("软件更新", 3);
            root.Controls.Add(card, 0, 0);
            card.Controls.Add(CreateFieldLabel("当前版本"), 0, 0);
            card.Controls.Add(CreateValueLabel("v" + CurrentVersion.ToString(3)), 1, 0);
            var actions = CreateInlinePanel();
            checkUpdateButton = CreateButton("检查更新", 100, false);
            installUpdateButton = CreateButton("在线更新", 100, true);
            cancelUpdateButton = CreateButton("取消", 70, false);
            installUpdateButton.Enabled = false;
            cancelUpdateButton.Enabled = false;
            checkUpdateButton.Click += async delegate { await CheckForUpdatesAsync(); };
            installUpdateButton.Click += async delegate { await InstallUpdateAsync(); };
            cancelUpdateButton.Click += delegate { updateCancellation?.Cancel(); };
            actions.Controls.Add(checkUpdateButton);
            actions.Controls.Add(installUpdateButton);
            actions.Controls.Add(cancelUpdateButton);
            card.Controls.Add(actions, 0, 1);
            card.SetColumnSpan(actions, 3);
            updateStatusLabel = new Label
            {
                Text = "从公开 GitHub Release 获取更新，无需登录。", AutoSize = true,
                MaximumSize = new Size(460, 0), Margin = new Padding(0, 10, 0, 4)
            };
            card.Controls.Add(updateStatusLabel, 0, 2);
            card.SetColumnSpan(updateStatusLabel, 3);
            releaseNotesTextBox = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Height = 160, MinimumSize = new Size(0, 160), BackColor = Color.White, Text = "点击“检查更新”查看新版本说明。"
            };
            root.Controls.Add(releaseNotesTextBox, 0, 1);
        }

        private static Version CurrentVersion
        {
            get { return ReleaseUpdateClient.NormalizeVersion(typeof(Program).Assembly.GetName().Version); }
        }

        private void SetUpdateBusy(bool busy)
        {
            checkUpdateButton.Enabled = !busy;
            installUpdateButton.Enabled = !busy && availableUpdate != null && availableUpdate.Version > CurrentVersion;
            cancelUpdateButton.Enabled = busy;
        }

        private async Task CheckForUpdatesAsync()
        {
            if (updateCancellation != null) return;
            mainTabs.SelectedTab = updatePage;
            var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            updateCancellation = cancellation;
            availableUpdate = null;
            SetUpdateBusy(true);
            updateStatusLabel.Text = "正在检查最新正式版本...";
            try
            {
                using (var client = new ReleaseUpdateClient())
                    availableUpdate = await client.CheckAsync(cancellation.Token);
                if (IsDisposed || Disposing) return;
                releaseNotesTextBox.Text = availableUpdate.Notes.Replace("\n", "\r\n").Replace("\r\r\n", "\r\n");
                updateStatusLabel.Text = availableUpdate.Version > CurrentVersion
                    ? "发现 " + availableUpdate.Tag + "，可点击“在线更新”。更新完成后将自动恢复当前保活状态。"
                    : "当前已经是最新版本。";
                WriteLog("检查更新完成：" + availableUpdate.Tag);
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !Disposing) updateStatusLabel.Text = "检查已取消或超时。";
            }
            catch (Exception ex)
            {
                WriteLog("检查更新失败：" + ex.Message);
                if (!IsDisposed && !Disposing) updateStatusLabel.Text = "检查失败：" + ex.Message;
            }
            finally
            {
                updateCancellation = null;
                cancellation.Dispose();
                if (!IsDisposed && !Disposing) SetUpdateBusy(false);
            }
        }

        private async Task InstallUpdateAsync()
        {
            if (updateCancellation != null || availableUpdate == null || availableUpdate.Version <= CurrentVersion) return;
            if (MessageBox.Show("下载并安装 " + availableUpdate.Tag + "？\r\n将校验文件、保留旧版备份并自动重启。可能需要 Windows 管理员授权。",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (!SaveSettings(true)) return;
            var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            updateCancellation = cancellation;
            SetUpdateBusy(true);
            string requestPath = null;
            try
            {
                var directory = UpdateInstaller.CreateStagingDirectory();
                DownloadedUpdate downloaded;
                var progress = new Progress<int>(percent =>
                {
                    if (!IsDisposed && !Disposing) updateStatusLabel.Text = "正在下载更新：" + percent + "%（保活仍在运行）";
                });
                using (var client = new ReleaseUpdateClient())
                    downloaded = await client.DownloadAsync(availableUpdate, directory, progress, cancellation.Token);
                if (IsDisposed || Disposing) return;
                if (!SaveSettings(true)) return;
                using (var currentProcess = Process.GetCurrentProcess())
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    requestPath = UpdateInstaller.WriteRequest(directory, new UpdateInstallRequest
                    {
                        ParentProcessId = Environment.ProcessId,
                        ParentStartTimeUtcTicks = currentProcess.StartTime.ToUniversalTime().Ticks,
                        OriginalUserSid = identity.User.Value, TargetPath = Application.ExecutablePath,
                        ExpectedHash = downloaded.Sha256, ResumeKeepAlive = schedule.Enabled,
                        RefreshStartupTask = IsStartupTaskRegistered(),
                        LogPath = Path.Combine(Path.GetDirectoryName(settingsPath), "runtime.log")
                    });
                }
                updateStatusLabel.Text = "文件校验通过，正在准备更新器...";
                using (var helper = UpdateInstaller.StartHelper(downloaded.ExecutablePath, requestPath))
                    await UpdateInstaller.WaitForHandoffAsync(helper, requestPath, cancellation.Token);
                if (IsDisposed || Disposing) return;
                WriteLog("更新器已就绪，准备替换为 " + availableUpdate.Tag);
                reallyExit = true;
                Close();
            }
            catch (OperationCanceledException)
            {
                if (!IsDisposed && !Disposing) updateStatusLabel.Text = "更新已取消，当前程序继续运行。";
            }
            catch (Exception ex)
            {
                WriteLog("在线更新失败：" + ex.Message);
                if (!IsDisposed && !Disposing) updateStatusLabel.Text = "更新未完成：" + ex.Message;
            }
            finally
            {
                updateCancellation = null;
                cancellation.Dispose();
                if (!IsDisposed && !Disposing) SetUpdateBusy(false);
            }
        }

        private TabPage CreateTabPage(string text)
        {
            var page = new TabPage(text);
            page.BackColor = Color.FromArgb(246, 248, 251);
            page.Padding = new Padding(0, 10, 0, 0);
            page.AutoScroll = true;
            return page;
        }

        private void BuildKeepAlivePage(TabPage page)
        {
            var root = CreatePageLayout(3);
            page.Controls.Add(root);

            var clientCard = CreateCard("云电脑客户端", 3);
            root.Controls.Add(clientCard, 0, 0);

            clientCard.Controls.Add(CreateFieldLabel("客户端路径"), 0, 0);
            clientPathTextBox = CreateTextBox();
            clientCard.Controls.Add(clientPathTextBox, 1, 0);
            var browseButton = CreateButton("浏览...", 82, false);
            browseButton.Margin = new Padding(0, 5, 0, 5);
            browseButton.Click += delegate { BrowseClientPath(); };
            clientCard.Controls.Add(browseButton, 2, 0);

            clientCard.Controls.Add(CreateFieldLabel("连接间隔"), 0, 1);
            intervalNumeric = new NumericUpDown { Minimum = 1, Maximum = KeepAliveSchedule.MaximumIntervalMinutes, Value = KeepAliveSchedule.DefaultIntervalMinutes, Width = 90 };
            intervalNumeric.ValueChanged += delegate
            {
                if (loadingSettings || !schedule.Enabled) return;
                schedule.ChangeInterval(Environment.TickCount64, (int)intervalNumeric.Value);
                UpdateStatus("连接间隔已立即更新。");
            };
            var intervalPanel = CreateValuePanel(intervalNumeric, "分钟，推荐 360，最长 720 分钟");
            clientCard.Controls.Add(intervalPanel, 1, 1);
            clientCard.SetColumnSpan(intervalPanel, 2);

            startWithWindowsCheckBox = CreateCheckBox("开机自动运行本工具并启用保活", false);
            startWithWindowsCheckBox.CheckedChanged += delegate
            {
                if (!loadingSettings)
                {
                    SetStartWithWindows(startWithWindowsCheckBox.Checked);
                }
            };
            clientCard.Controls.Add(startWithWindowsCheckBox, 1, 2);
            clientCard.SetColumnSpan(startWithWindowsCheckBox, 2);

            var killCard = CreateCard("客户端收尾", 2);
            root.Controls.Add(killCard, 0, 1);

            killClientDelayNumeric = new NumericUpDown { Minimum = 5, Maximum = 600, Value = 120, Width = 90 };
            killCard.Controls.Add(CreateFieldLabel("结束延迟"), 0, 0);
            var killDelayPanel = CreateValuePanel(killClientDelayNumeric, "秒，默认 120 秒，请确认已完成连接");
            killCard.Controls.Add(killDelayPanel, 1, 0);
            killCard.SetColumnSpan(killDelayPanel, 2);

            autoKillClientCheckBox = CreateCheckBox("启动客户端后自动结束客户端进程", true);
            autoKillClientCheckBox.Margin = new Padding(0, 2, 0, 0);
            killCard.Controls.Add(autoKillClientCheckBox, 1, 1);
            killCard.SetColumnSpan(autoKillClientCheckBox, 2);

            var actionBar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = Color.FromArgb(246, 248, 251),
                Margin = new Padding(0, 0, 0, 4),
                Padding = new Padding(0, 0, 0, 0)
            };

            startButton = CreateButton("开始保活", 104, true);
            startButton.Margin = new Padding(0, 0, 8, 0);
            stopButton = CreateButton("停止", 82, false);
            stopButton.Margin = new Padding(0, 0, 8, 0);
            var triggerButton = CreateButton("立即保活", 104, false);
            triggerButton.Margin = new Padding(0, 0, 8, 0);
            var saveButton = CreateButton("保存设置", 104, false);
            saveButton.Margin = new Padding(0);
            stopButton.Enabled = false;

            startButton.Click += delegate { StartKeepAlive(); };
            stopButton.Click += delegate { StopKeepAlive(); };
            triggerButton.Click += delegate { RunKeepAliveNow(); };
            saveButton.Click += delegate { if (SaveSettings(true)) MessageBox.Show("设置已保存。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information); };

            actionBar.Controls.Add(startButton);
            actionBar.Controls.Add(stopButton);
            actionBar.Controls.Add(triggerButton);
            actionBar.Controls.Add(saveButton);
            root.Controls.Add(actionBar, 0, 2);
        }

        private void BuildStartupPage(TabPage page)
        {
            var root = CreatePageLayout(2);
            page.Controls.Add(root);

            var frpCard = CreateCard("FRP", 2);
            root.Controls.Add(frpCard, 0, 0);

            frpCard.Controls.Add(CreateFieldLabel("FRP 目录"), 0, 0);
            frpDirectoryTextBox = CreateTextBox();
            frpCard.Controls.Add(frpDirectoryTextBox, 1, 0);
            var browseFrpButton = CreateButton("浏览...", 82, false);
            browseFrpButton.Margin = new Padding(0, 5, 0, 5);
            browseFrpButton.Click += delegate { BrowseFrpDirectory(); };
            frpCard.Controls.Add(browseFrpButton, 2, 0);

            var frpcActionPanel = CreateInlinePanel();
            autoStartFrpcCheckBox = CreateCheckBox("打开本工具时自动启动 frpc", false);
            autoStartFrpcCheckBox.AutoSize = true;
            autoStartFrpcCheckBox.Dock = DockStyle.None;
            autoStartFrpcCheckBox.Margin = new Padding(0, 4, 12, 0);
            var startFrpcButton = CreateButton("启动 frpc", 100, false);
            startFrpcButton.Margin = new Padding(0);
            startFrpcButton.Click += delegate { StartFrpc(true); };
            frpcActionPanel.Controls.Add(autoStartFrpcCheckBox);
            frpcActionPanel.Controls.Add(startFrpcButton);
            frpCard.Controls.Add(frpcActionPanel, 1, 1);
            frpCard.SetColumnSpan(frpcActionPanel, 2);

            var passwordCard = CreateCard("当前登录用户密码", 4);
            root.Controls.Add(passwordCard, 0, 1);

            passwordCard.Controls.Add(CreateFieldLabel("当前账户"), 0, 0);
            var accountLabel = CreateValueLabel(Environment.UserDomainName + "\\" + Environment.UserName);
            passwordCard.Controls.Add(accountLabel, 1, 0);
            passwordCard.SetColumnSpan(accountLabel, 2);

            passwordCard.Controls.Add(CreateFieldLabel("新密码"), 0, 1);
            newPasswordTextBox = CreateTextBox();
            newPasswordTextBox.UseSystemPasswordChar = true;
            passwordCard.Controls.Add(newPasswordTextBox, 1, 1);

            passwordVisibilityButton = CreateButton("👁", 42, false);
            passwordVisibilityButton.Dock = DockStyle.Left;
            passwordVisibilityButton.Margin = new Padding(0, 5, 0, 5);
            passwordVisibilityButton.Font = new Font("Segoe UI Symbol", 10F);
            passwordVisibilityButton.AccessibleName = "显示密码";
            passwordVisibilityButton.Click += delegate
            {
                newPasswordVisible = !newPasswordVisible;
                newPasswordTextBox.UseSystemPasswordChar = !newPasswordVisible;
                passwordVisibilityButton.Text = newPasswordVisible ? "🙈" : "👁";
                passwordVisibilityButton.AccessibleName = newPasswordVisible ? "隐藏密码" : "显示密码";
            };
            passwordCard.Controls.Add(passwordVisibilityButton, 2, 1);

            autoChangePasswordCheckBox = CreateCheckBox("登录后自动设置当前用户密码", false);
            autoChangePasswordCheckBox.Margin = new Padding(0, 2, 0, 0);
            passwordCard.Controls.Add(autoChangePasswordCheckBox, 1, 2);
            passwordCard.SetColumnSpan(autoChangePasswordCheckBox, 2);

            var passwordActionPanel = CreateInlinePanel();
            var registerTaskButton = CreateButton("注册开机后台保活", 220, false);
            registerTaskButton.Margin = new Padding(0);
            registerTaskButton.Click += delegate { RegisterStartupTaskFromUi(); };
            passwordActionPanel.Controls.Add(registerTaskButton);
            passwordActionPanel.Controls.Add(CreateHintLabel("首次注册需管理员授权，之后开机无需确认。"));
            passwordCard.Controls.Add(passwordActionPanel, 1, 3);
            passwordCard.SetColumnSpan(passwordActionPanel, 2);
        }

        private void BuildStatusPage(TabPage page)
        {
            var card = CreateCard("运行状态", 1);
            card.Dock = DockStyle.Fill;
            page.Controls.Add(card);

            statusLabel = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.TopLeft,
                Padding = new Padding(12),
                BackColor = Color.White,
                ForeColor = Color.FromArgb(44, 55, 72),
                Font = new Font("Consolas", 9F)
            };
            card.Controls.Add(statusLabel, 0, 0);
            card.SetColumnSpan(statusLabel, 3);
        }

        private TableLayoutPanel CreatePageLayout(int rows)
        {
            var root = new TableLayoutPanel();
            root.Dock = DockStyle.Top;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 1;
            root.RowCount = rows;
            root.BackColor = Color.FromArgb(246, 248, 251);
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var i = 0; i < rows; i++)
            {
                root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            }
            return root;
        }

        private TableLayoutPanel CreateCard(string title, int rows)
        {
            return CreateCard(title, rows, false);
        }

        private TableLayoutPanel CreateCard(string title, int rows, bool expandTextArea)
        {
            var card = new TableLayoutPanel();
            card.Dock = DockStyle.Top;
            card.AutoSize = true;
            card.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            card.Margin = new Padding(0, 0, 0, 10);
            card.Padding = new Padding(12, 32, 12, 8);
            card.ColumnCount = 3;
            card.RowCount = rows;
            card.BackColor = Color.White;
            card.CellBorderStyle = TableLayoutPanelCellBorderStyle.None;
            card.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
            card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            card.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
            for (var i = 0; i < rows; i++)
            {
                var expands = expandTextArea && i == 2;
                card.RowStyles.Add(new RowStyle(expands ? SizeType.Percent : SizeType.AutoSize, expands ? 100 : 0));
            }
            card.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (var pen = new Pen(Color.FromArgb(224, 230, 238)))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
                }
                using (var brush = new SolidBrush(Color.FromArgb(24, 35, 53)))
                {
                    e.Graphics.DrawString(title, new Font(Font.FontFamily, 10F, FontStyle.Bold), brush, 14, 12);
                }
            };
            return card;
        }

        private Label CreateFieldLabel(string text)
        {
            return new Label
            {
                Text = text,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(93, 106, 126),
                Margin = new Padding(0)
            };
        }

        private Label CreateHintLabel(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Padding = new Padding(8, 8, 0, 0),
                ForeColor = Color.FromArgb(109, 122, 141)
            };
        }

        private Label CreateValueLabel(string text)
        {
            return new Label
            {
                Text = text,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                ForeColor = Color.FromArgb(109, 122, 141),
                Margin = new Padding(0)
            };
        }

        private TextBox CreateTextBox()
        {
            return new TextBox
            {
                Dock = DockStyle.Fill,
                AutoSize = false,
                Height = 32,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font(Font.FontFamily, 9F),
                Margin = new Padding(0, 5, 8, 5)
            };
        }

        private CheckBox CreateCheckBox(string text, bool isChecked)
        {
            return new CheckBox
            {
                Text = text,
                Checked = isChecked,
                Dock = DockStyle.Fill,
                FlatStyle = FlatStyle.System,
                ForeColor = Color.FromArgb(44, 55, 72)
            };
        }

        private FlowLayoutPanel CreateInlinePanel()
        {
            return new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                BackColor = Color.White,
                Margin = new Padding(0, 2, 0, 0)
            };
        }

        private TableLayoutPanel CreateValuePanel(Control valueControl, string hintText)
        {
            var panel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = Color.White,
                Margin = new Padding(0, 2, 0, 0),
                Padding = new Padding(0)
            };
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 98));
            panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            valueControl.Dock = DockStyle.Fill;
            valueControl.Margin = new Padding(0, 5, 8, 5);
            panel.Controls.Add(valueControl, 0, 0);

            panel.Controls.Add(new Label
            {
                Text = hintText,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 0, 0),
                ForeColor = Color.FromArgb(109, 122, 141),
                Margin = new Padding(0)
            }, 1, 0);

            return panel;
        }

        private Button CreateButton(string text, int width, bool primary)
        {
            var button = new Button
            {
                Text = text,
                Width = width,
                Height = 32,
                FlatStyle = FlatStyle.Flat,
                BackColor = primary ? Color.FromArgb(31, 111, 235) : Color.White,
                ForeColor = primary ? Color.White : Color.FromArgb(44, 55, 72),
                Margin = new Padding(6, 0, 0, 0),
                Cursor = Cursors.Hand
            };
            button.FlatAppearance.BorderColor = primary ? Color.FromArgb(31, 111, 235) : Color.FromArgb(207, 216, 228);
            button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(24, 94, 201) : Color.FromArgb(241, 245, 249);
            return button;
        }

        private void ConfigureTrayIcon()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("显示窗口", null, delegate { ShowFromTray(); });
            menu.Items.Add("立即保活", null, delegate { RunKeepAliveNow(); });
            menu.Items.Add("启动 frpc", null, delegate { StartFrpc(true); });
            menu.Items.Add("注册计划任务", null, delegate { RegisterStartupTaskFromUi(); });
            menu.Items.Add("检查更新", null, async delegate { ShowFromTray(); await CheckForUpdatesAsync(); });
            menu.Items.Add("退出", null, delegate { ExitApplication(); });

            trayIcon.Icon = SystemIcons.Application;
            trayIcon.Text = "移动云电脑保活";
            trayIcon.Visible = true;
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += delegate { ShowFromTray(); };
        }

        private void BrowseClientPath()
        {
            using (var dialog = new System.Windows.Forms.OpenFileDialog())
            {
                dialog.Filter = "程序 (*.exe)|*.exe|所有文件 (*.*)|*.*";
                dialog.FileName = clientPathTextBox.Text;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    clientPathTextBox.Text = dialog.FileName;
                }
            }
        }

        private void BrowseFrpDirectory()
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "请选择包含 frpc.exe 的 FRP 目录";
                dialog.SelectedPath = frpDirectoryTextBox.Text.Trim();
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    frpDirectoryTextBox.Text = dialog.SelectedPath;
                }
            }
        }

        private void StartKeepAlive(bool showMessage = true)
        {
            if (showMessage && !ValidateClientPath())
            {
                return;
            }

            SaveSettings(showMessage);
            timer.Stop();
            schedule.Start(Environment.TickCount64, (int)intervalNumeric.Value);
            timer.Start();

            startButton.Enabled = false;
            stopButton.Enabled = true;

            WriteLog("定时保活已启动，间隔 " + intervalNumeric.Value + " 分钟。");
            RunKeepAliveAttempt(false);
        }

        private void RunKeepAliveNow()
        {
            if (!timer.Enabled)
            {
                StartKeepAlive();
                return; // StartKeepAlive already makes the first attempt.
            }

            RunKeepAliveAttempt(true);
        }

        private void StopKeepAlive()
        {
            timer.Stop();
            schedule.Stop();
            CancelPendingClientKills();
            startButton.Enabled = true;
            stopButton.Enabled = false;
            UpdateStatus("已停止。");
            WriteLog("定时保活已停止。");
            SaveSettings();
        }

        private void OnTimerTick(object sender, EventArgs e)
        {
            if (background && Program.DesktopRunning())
            {
                timer.Stop();
                foreach (var client in pendingClientKills.Values)
                {
                    try { if (client != null && !client.HasExited) client.Kill(); }
                    catch (Exception ex) { WriteLog("接管时结束后台客户端失败：" + ex.Message); }
                }
                WriteLog("桌面程序接管，后台保活退出。");
                Application.ExitThread();
                return;
            }
            if (schedule.IsDue(Environment.TickCount64)) RunKeepAliveAttempt(false);
            else UpdateStatus(lastStatusMessage);
        }

        private void RunKeepAliveAttempt(bool showMessage)
        {
            if (isAttemptRunning || !schedule.Enabled) return;
            isAttemptRunning = true;
            try
            {
                var started = LaunchClient(showMessage);
                schedule.CompleteAttempt(Environment.TickCount64, started);
                var message = started
                    ? "已启动客户端；实际云连接尚未验证。"
                    : "客户端启动失败，5 分钟后重试。";
                UpdateStatus(message);
                WriteLog(message);
            }
            catch (Exception ex)
            {
                schedule.CompleteAttempt(Environment.TickCount64, false);
                WriteLog("保活尝试异常，5 分钟后重试：" + ex);
                UpdateStatus("保活尝试异常，5 分钟后重试：" + ex.Message);
            }
            finally
            {
                isAttemptRunning = false;
            }
        }

        private bool LaunchClient(bool showMessage)
        {
            if (!ValidateClientPath(showMessage))
            {
                return false;
            }

            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = clientPathTextBox.Text.Trim(),
                    WorkingDirectory = Path.GetDirectoryName(clientPathTextBox.Text.Trim()),
                    UseShellExecute = !background
                };
                var process = Process.Start(info);
                ScheduleClientKill(process);
                UpdateStatus("已启动云电脑客户端。");

                if (showMessage)
                {
                    trayIcon.ShowBalloonTip(2500, Text, "已启动云电脑客户端。", ToolTipIcon.Info);
                }

                return true;
            }
            catch (Exception ex)
            {
                WriteLog("启动客户端失败：" + ex);
                if (showMessage) MessageBox.Show("启动客户端失败：\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                UpdateStatus("启动失败：" + ex.Message);
                return false;
            }
        }

        private void ScheduleClientKill(Process process)
        {
            if (!autoKillClientCheckBox.Checked)
            {
                lastClientKillStatus = "未启用";
                if (process != null) process.Dispose();
                return;
            }

            SaveSettings();
            var delaySeconds = (int)killClientDelayNumeric.Value;
            var clientPath = clientPathTextBox.Text.Trim();
            var processName = Path.GetFileNameWithoutExtension(clientPath);

            lastClientKillStatus = "已安排 " + delaySeconds + " 秒后结束客户端";
            var killTimer = new Timer();
            killTimer.Interval = delaySeconds * 1000;
            killTimer.Tick += delegate
            {
                killTimer.Stop();
                killTimer.Dispose();
                pendingClientKills.Remove(killTimer);
                KillClientProcess(process, processName, clientPath);
            };
            pendingClientKills.Add(killTimer, process);
            killTimer.Start();
        }

        private void CancelPendingClientKills()
        {
            foreach (var pending in pendingClientKills)
            {
                pending.Key.Stop();
                pending.Key.Dispose();
                if (pending.Value != null) pending.Value.Dispose();
            }
            pendingClientKills.Clear();
        }

        private void KillClientProcess(Process startedProcess, string processName, string clientPath)
        {
            var killed = 0;

            try
            {
                if (startedProcess != null)
                {
                    startedProcess.Refresh();
                    if (!startedProcess.HasExited)
                    {
                        startedProcess.Kill();
                        killed++;
                    }
                }
            }
            catch
            {
            }

            try
            {
                foreach (var process in Process.GetProcessesByName(processName))
                {
                    using (process)
                    {
                        if (!IsSameExecutable(process, clientPath)) continue;
                        try
                        {
                            process.Kill();
                            killed++;
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }

            if (startedProcess != null) startedProcess.Dispose();
            lastClientKillStatus = killed > 0 ? "已结束客户端进程 " + killed + " 个" : "未发现需要结束的客户端进程";
            WriteLog(lastClientKillStatus);
            UpdateStatus(lastClientKillStatus);
        }

        private bool IsSameExecutable(Process process, string expectedPath)
        {
            try
            {
                using var current = Process.GetCurrentProcess();
                if (process.SessionId != current.SessionId) return false;
                var actualPath = process.MainModule.FileName;
                return string.Equals(actualPath, expectedPath, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private void RunStartupTasks()
        {
            if (autoStartFrpcCheckBox.Checked)
            {
                StartFrpc(false);
            }

            if (autoChangePasswordCheckBox.Checked && IsStartedFromWindowsStartup())
            {
                SetCurrentUserPassword(false);
            }
        }

        private string StartFrpc(bool showMessage)
        {
            SaveSettings();

            var directory = frpDirectoryTextBox.Text.Trim();
            if (directory.Length == 0)
            {
                var message = "未设置 FRP 目录。";
                if (showMessage) MessageBox.Show(message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                lastFrpStatus = message;
                UpdateStatus(message);
                return message;
            }

            if (!Directory.Exists(directory))
            {
                var message = "FRP 目录不存在。";
                if (showMessage) MessageBox.Show(message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                lastFrpStatus = message;
                UpdateStatus(message);
                return message;
            }

            var frpcPath = Path.Combine(directory, "frpc.exe");
            if (!File.Exists(frpcPath))
            {
                var message = "FRP 目录中找不到 frpc.exe。";
                if (showMessage) MessageBox.Show(message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                lastFrpStatus = message;
                UpdateStatus(message);
                return message;
            }

            if (IsProcessRunning("frpc"))
            {
                var message = "frpc 已在运行，未重复启动。";
                if (showMessage) trayIcon.ShowBalloonTip(2500, Text, message, ToolTipIcon.Info);
                lastFrpStatus = message;
                UpdateStatus(message);
                return message;
            }

            var arguments = GetFrpcArguments(directory);
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = frpcPath,
                    Arguments = arguments,
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(info);

                var message = "已启动 frpc。";
                if (showMessage) trayIcon.ShowBalloonTip(2500, Text, message, ToolTipIcon.Info);
                lastFrpStatus = message;
                UpdateStatus(message);
                return message;
            }
            catch (Exception ex)
            {
                var message = "启动 frpc 失败：" + ex.Message;
                if (showMessage) MessageBox.Show(message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
                lastFrpStatus = message;
                UpdateStatus(message);
                return message;
            }
        }

        private string GetFrpcArguments(string directory)
        {
            var toml = Path.Combine(directory, "frpc.toml");
            if (File.Exists(toml)) return "-c \"" + toml + "\"";

            var ini = Path.Combine(directory, "frpc.ini");
            if (File.Exists(ini)) return "-c \"" + ini + "\"";

            return string.Empty;
        }

        private bool IsProcessRunning(string processName)
        {
            try
            {
                return Process.GetProcessesByName(processName).Length > 0;
            }
            catch
            {
                return false;
            }
        }

        private string SetCurrentUserPassword(bool showMessage)
        {
            var newPassword = newPasswordTextBox.Text;

            if (newPassword.Length == 0)
            {
                return ReportPasswordChange("请填写新密码。", showMessage, true);
            }

            try
            {
                SaveSettings();
                var userInfo = new UserInfo1003();
                var passwordPointer = Marshal.StringToHGlobalUni(newPassword);
                int status;
                int parameterError;
                try
                {
                    userInfo.Password = passwordPointer;
                    status = NetUserSetInfo(
                        null,
                        Environment.UserName,
                        UserInfoLevelPassword,
                        ref userInfo,
                        out parameterError);
                }
                finally
                {
                    Marshal.ZeroFreeGlobalAllocUnicode(passwordPointer);
                }

                if (status != 0)
                {
                    var message = status == 5
                        ? "修改当前登录用户密码失败：需要以管理员身份运行本工具（错误码 5：拒绝访问）。"
                        : "修改当前登录用户密码失败：错误码 " + status + "（" + new Win32Exception(status).Message + "）";
                    if (parameterError > 0)
                    {
                        message += " 参数位置：" + parameterError + "。";
                    }
                    return ReportPasswordChange(message, showMessage, true);
                }

                var successMessage = "当前登录用户密码设置成功。";
                lastPasswordChangeStatus = successMessage;
                UpdateStatus(successMessage);
                if (showMessage)
                {
                    MessageBox.Show(successMessage, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return successMessage;
            }
            catch (Exception ex)
            {
                var message = "修改当前用户密码失败：" + ex.Message;
                return ReportPasswordChange(message, showMessage, true);
            }
        }

        private string ReportPasswordChange(string message, bool showMessage, bool warning)
        {
            lastPasswordChangeStatus = message;
            UpdateStatus(message);
            if (showMessage)
            {
                MessageBox.Show(
                    message,
                    Text,
                    MessageBoxButtons.OK,
                    warning ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
            return message;
        }

        private string ProtectPassword(string password)
        {
            if (string.IsNullOrEmpty(password))
            {
                return string.Empty;
            }

            var plainBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                var protectedBytes = ProtectedData.Protect(plainBytes, null, PasswordProtectionScope);
                try
                {
                    return Convert.ToBase64String(protectedBytes);
                }
                finally
                {
                    Array.Clear(protectedBytes, 0, protectedBytes.Length);
                }
            }
            finally
            {
                Array.Clear(plainBytes, 0, plainBytes.Length);
            }
        }

        private string UnprotectPassword(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            try
            {
                return UnprotectPassword(value, PasswordProtectionScope);
            }
            catch
            {
                try
                {
                    return UnprotectPassword(value, DataProtectionScope.CurrentUser);
                }
                catch
                {
                    return string.Empty;
                }
            }
        }

        private string UnprotectPassword(string value, DataProtectionScope scope)
        {
            var protectedBytes = Convert.FromBase64String(value);
            try
            {
                var plainBytes = ProtectedData.Unprotect(protectedBytes, null, scope);
                try
                {
                    return Encoding.UTF8.GetString(plainBytes);
                }
                finally
                {
                    Array.Clear(plainBytes, 0, plainBytes.Length);
                }
            }
            finally
            {
                Array.Clear(protectedBytes, 0, protectedBytes.Length);
            }
        }

        private bool ValidateClientPath(bool showMessage = true)
        {
            var path = clientPathTextBox.Text.Trim();
            if (File.Exists(path))
            {
                return true;
            }

            if (showMessage) MessageBox.Show("找不到云电脑客户端程序，请检查路径。", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            UpdateStatus("客户端路径无效。");
            return false;
        }

        private void UpdateStatus(string message)
        {
            lastStatusMessage = message;
            var remaining = schedule.Remaining(Environment.TickCount64);
            var nextRunAt = remaining.HasValue ? DateTime.Now.Add(remaining.Value) : (DateTime?)null;
            var builder = new StringBuilder();
            builder.AppendLine("状态：" + message);
            builder.AppendLine("当前时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            builder.AppendLine("客户端：" + clientPathTextBox.Text.Trim());
            builder.AppendLine("间隔：" + intervalNumeric.Value + " 分钟");
            builder.AppendLine("客户端自动结束：" + (autoKillClientCheckBox.Checked ? killClientDelayNumeric.Value + " 秒后执行" : "未启用"));
            builder.AppendLine("结束客户端状态：" + lastClientKillStatus);
            builder.AppendLine("FRP 目录：" + (frpDirectoryTextBox.Text.Trim().Length == 0 ? "未设置" : frpDirectoryTextBox.Text.Trim()));
            builder.AppendLine("FRP 状态：" + lastFrpStatus);
            builder.AppendLine("密码修改状态：" + lastPasswordChangeStatus);
            builder.AppendLine("计划任务状态：" + lastStartupTaskStatus);
            builder.AppendLine("下次计划连接：" + (nextRunAt.HasValue ? nextRunAt.Value.ToString("yyyy-MM-dd HH:mm:ss") : "无"));
            builder.AppendLine("运行日志：" + Path.Combine(Path.GetDirectoryName(settingsPath), "runtime.log"));
            statusLabel.Text = builder.ToString();
            trayIcon.Text = nextRunAt.HasValue ? "移动云电脑保活 - 运行中" : "移动云电脑保活";
        }

        private void LoadSettings()
        {
            loadingSettings = true;
            clientPathTextBox.Text = DefaultClientPath;

            var settings = ReadSettings();
            if (settings.ContainsKey("ClientPath")) clientPathTextBox.Text = settings["ClientPath"];
            if (settings.ContainsKey("IntervalMinutes"))
            {
                decimal value;
                if (decimal.TryParse(settings["IntervalMinutes"], out value))
                {
                    intervalNumeric.Value = Math.Min(intervalNumeric.Maximum, Math.Max(intervalNumeric.Minimum, value));
                }
            }
            if (settings.ContainsKey("AutoKillClient")) autoKillClientCheckBox.Checked = settings["AutoKillClient"] == "true";
            if (settings.ContainsKey("KillClientDelaySeconds"))
            {
                decimal value;
                if (decimal.TryParse(settings["KillClientDelaySeconds"], out value))
                {
                    killClientDelayNumeric.Value = Math.Min(killClientDelayNumeric.Maximum, Math.Max(killClientDelayNumeric.Minimum, value));
                }
            }
            if (settings.ContainsKey("FrpDirectory")) frpDirectoryTextBox.Text = settings["FrpDirectory"];
            if (settings.ContainsKey("AutoStartFrpc")) autoStartFrpcCheckBox.Checked = settings["AutoStartFrpc"] == "true";
            if (settings.ContainsKey("AutoChangePassword")) autoChangePasswordCheckBox.Checked = settings["AutoChangePassword"] == "true";
            if (!background && settings.ContainsKey("NewPasswordProtectedBase64")) newPasswordTextBox.Text = UnprotectPassword(settings["NewPasswordProtectedBase64"]);

            if (background) { loadingSettings = false; return; }
            RemoveLegacyStartupEntry();
            startWithWindowsCheckBox.Checked = IsStartWithWindowsEnabled();
            lastStartupTaskStatus = GetStartupTaskStatus();
            loadingSettings = false;
        }

        private Dictionary<string, string> ReadSettings()
        {
            var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!File.Exists(settingsPath))
            {
                return settings;
            }

            try
            {
                foreach (var line in File.ReadAllLines(settingsPath, Encoding.UTF8))
                {
                    var index = line.IndexOf('=');
                    if (index <= 0) continue;
                    settings[line.Substring(0, index)] = line.Substring(index + 1);
                }
            }
            catch (Exception ex)
            {
                settingsReadFailed = true;
                WriteLog("读取配置失败，保留原文件：" + ex);
            }
            return settings;
        }

        private bool SaveSettings(bool showMessage = false)
        {
            if (background) return true;
            string temporaryPath = null;
            try
            {
                if (settingsReadFailed) throw new IOException("原配置读取失败，为保护原文件，本次未覆盖配置。请检查文件权限并重启工具。");
                Directory.CreateDirectory(Path.GetDirectoryName(settingsPath));
                var lines = new[]
                {
                    "ClientPath=" + clientPathTextBox.Text.Trim(),
                    "IntervalMinutes=" + intervalNumeric.Value,
                    "AutoKillClient=" + autoKillClientCheckBox.Checked.ToString().ToLowerInvariant(),
                    "KillClientDelaySeconds=" + killClientDelayNumeric.Value,
                    "FrpDirectory=" + frpDirectoryTextBox.Text.Trim(),
                    "AutoStartFrpc=" + autoStartFrpcCheckBox.Checked.ToString().ToLowerInvariant(),
                    "AutoChangePassword=" + autoChangePasswordCheckBox.Checked.ToString().ToLowerInvariant(),
                    "NewPasswordProtectedBase64=" + ProtectPassword(newPasswordTextBox.Text)
                };
                temporaryPath = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temporaryPath, lines, Encoding.UTF8);
                File.Move(temporaryPath, settingsPath, true);
                return true;
            }
            catch (Exception ex)
            {
                WriteLog("保存配置失败：" + ex);
                if (showMessage) MessageBox.Show("保存配置失败：\r\n" + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            finally
            {
                try { if (temporaryPath != null && File.Exists(temporaryPath)) File.Delete(temporaryPath); }
                catch { }
            }
        }

        private void WriteLog(string message)
        {
            try
            {
                var directory = Path.GetDirectoryName(settingsPath);
                Directory.CreateDirectory(directory);
                var logPath = Path.Combine(directory, "runtime.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 1024 * 1024)
                    File.Move(logPath, logPath + ".previous", true);
                File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine, Encoding.UTF8);
            }
            catch { } // A full disk or unavailable log directory must not stop keep-alive.
        }

        private void RegisterStartupTaskFromUi()
        {
            if (autoChangePasswordCheckBox.Checked && newPasswordTextBox.Text.Length == 0)
            {
                lastStartupTaskStatus = "未注册：请先填写新密码。";
                UpdateStatus(lastStartupTaskStatus);
                MessageBox.Show(lastStartupTaskStatus, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!SaveSettings(true))
            {
                lastStartupTaskStatus = "未注册，保存设置失败。";
                UpdateStatus(lastStartupTaskStatus);
                return;
            }

            string errorMessage;
            if (!RunElevatedTaskOperation(RegisterStartupTaskArgument, out errorMessage))
            {
                lastStartupTaskStatus = errorMessage;
                UpdateStatus(errorMessage);
                if (!string.IsNullOrEmpty(errorMessage))
                {
                    MessageBox.Show(errorMessage, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            RemoveLegacyStartupEntry();
            SetStartWithWindowsCheckbox(true);
            lastStartupTaskStatus = "已注册，开机后台运行，登录后托盘接管";
            UpdateStatus(lastStartupTaskStatus);
            MessageBox.Show(
                "开机后将自动在后台尝试保活，登录后由托盘接管。若移动云客户端需要交互桌面，登录前可能无法连接。",
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        private void SetStartWithWindows(bool enabled)
        {
            if (enabled)
            {
                if (IsStartupTaskRegistered())
                {
                    // Always re-register: an older task may still carry the 72-hour limit.
                    lastStartupTaskStatus = "正在更新已有计划任务...";
                }

                if (!SaveSettings(true))
                {
                    SetStartWithWindowsCheckbox(false);
                    lastStartupTaskStatus = "未注册，保存设置失败。";
                    UpdateStatus(lastStartupTaskStatus);
                    return;
                }

                string errorMessage;
                if (RunElevatedTaskOperation(RegisterStartupTaskArgument, out errorMessage))
                {
                    RemoveLegacyStartupEntry();
                    lastStartupTaskStatus = "已注册，运行不限时";
                    UpdateStatus(lastStartupTaskStatus);
                    return;
                }

                SetStartWithWindowsCheckbox(false);
                lastStartupTaskStatus = errorMessage;
                UpdateStatus(errorMessage);
                if (!string.IsNullOrEmpty(errorMessage))
                {
                    MessageBox.Show(errorMessage, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
                return;
            }

            RemoveLegacyStartupEntry();
            if (!IsStartupTaskRegistered())
            {
                lastStartupTaskStatus = "未注册";
                UpdateStatus(lastStartupTaskStatus);
                return;
            }

            string unregisterErrorMessage;
            if (RunElevatedTaskOperation(UnregisterStartupTaskArgument, out unregisterErrorMessage))
            {
                lastStartupTaskStatus = "已取消注册";
                UpdateStatus(lastStartupTaskStatus);
                return;
            }

            SetStartWithWindowsCheckbox(true);
            lastStartupTaskStatus = unregisterErrorMessage;
            UpdateStatus(unregisterErrorMessage);
            if (!string.IsNullOrEmpty(unregisterErrorMessage))
            {
                MessageBox.Show(unregisterErrorMessage, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private bool IsStartWithWindowsEnabled()
        {
            return IsStartupTaskRegistered();
        }

        private bool RunElevatedTaskOperation(string operationArgument, out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = operationArgument,
                    WorkingDirectory = Path.GetDirectoryName(Application.ExecutablePath),
                    UseShellExecute = true,
                    Verb = "runas"
                };
                var process = Process.Start(info);
                if (process == null)
                {
                    errorMessage = "无法启动管理员操作。";
                    return false;
                }

                using (process)
                {
                    process.WaitForExit();
                    if (process.ExitCode != 0)
                    {
                        errorMessage = "管理员操作未完成。";
                        return false;
                    }
                }

                return true;
            }
            catch (Win32Exception ex)
            {
                errorMessage = ex.NativeErrorCode == 1223
                    ? "已取消管理员授权。"
                    : "请求管理员权限失败：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = "请求管理员权限失败：" + ex.Message;
                return false;
            }
        }

        internal static bool RegisterWindowsStartupTask(out string errorMessage, string executablePath = null)
        {
            errorMessage = string.Empty;
            try
            {
                var serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType == null)
                {
                    errorMessage = "当前系统无法访问 Windows 任务计划程序。";
                    return false;
                }

                dynamic service = Activator.CreateInstance(serviceType);
                service.Connect();
                dynamic rootFolder = service.GetFolder("\\");
                dynamic taskDefinition = service.NewTask(0);
                var userId = GetCurrentUserId();

                taskDefinition.RegistrationInfo.Description = "移动云电脑保活无人值守启动任务";
                StartupTaskPolicy.Configure(taskDefinition.Settings);
                taskDefinition.Principal.UserId = userId;
                taskDefinition.Principal.LogonType = TaskLogonInteractiveToken;
                taskDefinition.Principal.RunLevel = TaskRunLevelHighest;

                dynamic trigger = taskDefinition.Triggers.Create(TaskTriggerLogon);
                trigger.Enabled = true;
                trigger.UserId = userId;

                dynamic action = taskDefinition.Actions.Create(TaskActionExec);
                executablePath = executablePath ?? Application.ExecutablePath;
                action.Path = executablePath;
                action.Arguments = StartupArgument;
                action.WorkingDirectory = Path.GetDirectoryName(executablePath);

                dynamic boot = service.NewTask(0);
                StartupTaskPolicy.ConfigureBoot(boot, userId, executablePath);
                rootFolder.RegisterTaskDefinition(BootTaskName, boot, TaskCreateOrUpdate,
                    userId, null, StartupTaskPolicy.S4U, null);

                rootFolder.RegisterTaskDefinition(
                    StartupTaskName,
                    taskDefinition,
                    TaskCreateOrUpdate,
                    null,
                    null,
                    TaskLogonInteractiveToken,
                    null);

                RemoveLegacyStartupEntry();
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = "注册 Windows 计划任务失败：\r\n" + ex.Message;
                return false;
            }
        }

        internal static bool UnregisterWindowsStartupTask(out string errorMessage)
        {
            errorMessage = string.Empty;
            try
            {
                var serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType != null)
                {
                    dynamic service = Activator.CreateInstance(serviceType);
                    service.Connect();
                    dynamic rootFolder = service.GetFolder("\\");
                    foreach (var name in new[] { BootTaskName, StartupTaskName })
                    try
                    {
                        rootFolder.DeleteTask(name, 0);
                    }
                    catch (COMException ex) when ((uint)ex.HResult == 0x80070002)
                    {
                    }
                }

                RemoveLegacyStartupEntry();
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = "取消注册 Windows 计划任务失败：\r\n" + ex.Message;
                return false;
            }
        }

        private static bool IsStartupTaskRegistered()
        {
            try
            {
                var serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType == null)
                {
                    return false;
                }

                dynamic service = Activator.CreateInstance(serviceType);
                service.Connect();
                dynamic rootFolder = service.GetFolder("\\");
                foreach (var name in new[] { StartupTaskName, BootTaskName })
                {
                    try { if (rootFolder.GetTask(name).Enabled) return true; }
                    catch (COMException ex) when ((uint)ex.HResult == 0x80070002) { }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static string GetStartupTaskStatus()
        {
            try
            {
                var serviceType = Type.GetTypeFromProgID("Schedule.Service");
                if (serviceType == null) return "任务计划程序不可用";
                dynamic service = Activator.CreateInstance(serviceType);
                service.Connect();
                dynamic task = service.GetFolder("\\").GetTask(StartupTaskName);
                if (!task.Enabled) return "任务已禁用，请重新注册";
                string limit = task.Definition.Settings.ExecutionTimeLimit;
                if (!StartupTaskPolicy.HasUnlimitedExecutionTime(limit))
                    return "旧任务存在运行时限，请点击“注册开机后台保活”更新";
                if (!string.Equals((string)task.Definition.Actions.Item(1).Path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    return "任务指向其他程序路径，请重新注册";
                dynamic boot;
                try { boot = service.GetFolder("\\").GetTask(BootTaskName); }
                catch { return "仅登录启动，请重新注册开机后台保活"; }
                dynamic definition = boot.Definition;
                if (!boot.Enabled || !definition.Triggers.Item(1).Enabled ||
                    (int)definition.Triggers.Item(1).Type != StartupTaskPolicy.BootTrigger ||
                    (int)definition.Principal.LogonType != StartupTaskPolicy.S4U ||
                    !StartupTaskPolicy.HasUnlimitedExecutionTime((string)definition.Settings.ExecutionTimeLimit) ||
                    (string)definition.Actions.Item(1).Arguments != "--boot" ||
                    !string.Equals((string)definition.Actions.Item(1).Path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
                    return "开机任务配置异常，请重新注册";
                return "已注册，运行不限时（开机后台运行，登录后托盘接管）";
            }
            catch { return "未注册或无法读取任务，请重新注册"; }
        }

        private static string GetCurrentUserId()
        {
            var domainName = Environment.UserDomainName;
            return string.IsNullOrWhiteSpace(domainName)
                ? Environment.UserName
                : domainName + "\\" + Environment.UserName;
        }

        private static void RemoveLegacyStartupEntry()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key != null)
                    {
                        key.DeleteValue(LegacyRunKeyName, false);
                    }
                }
            }
            catch
            {
            }
        }

        private void SetStartWithWindowsCheckbox(bool enabled)
        {
            loadingSettings = true;
            startWithWindowsCheckBox.Checked = enabled;
            loadingSettings = false;
        }

        private bool IsStartedFromWindowsStartup()
        {
            foreach (var argument in Environment.GetCommandLineArgs())
            {
                if (string.Equals(argument, StartupArgument, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private void ShowFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                trayIcon.ShowBalloonTip(2500, Text, "程序已隐藏到托盘，会继续按设置保活。", ToolTipIcon.Info);
                return;
            }

            SaveSettings();
            trayIcon.Visible = false;
            base.OnFormClosing(e);
        }

        private void ExitApplication()
        {
            reallyExit = true;
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                updateCancellation?.Cancel();
                CancelPendingClientKills();
                timer.Dispose();
                trayIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

