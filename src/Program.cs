using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: AssemblyTitle("Dọn dẹp ổ cứng")]
[assembly: AssemblyProduct("Dọn dẹp ổ cứng")]
[assembly: AssemblyDescription("Ứng dụng dọn file tạm, cache lập trình, dự án cũ và Thùng rác trên Windows.")]
[assembly: AssemblyCompany("Until You")]
[assembly: AssemblyCopyright("by Until You")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
[assembly: AssemblyInformationalVersion("1.2.0")]

namespace CleanSystem
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            PathPolicy.EnableLongPaths();
            bool smoke = args.Length == 1 && args[0] == "--smoke-test";
            try
            {
                int elevatedTempDays;
                string[] elevatedRows;
                bool elevatedTemp = TempElevation.TryReadArguments(args, out elevatedTempDays, out elevatedRows);
                var application = new Application();
                if (!smoke)
                {
                    application.DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs e) {
                        MessageBox.Show("Không thể hoàn tất thao tác.\n" + e.Exception.Message, "Dọn dẹp ổ cứng", MessageBoxButton.OK, MessageBoxImage.Error);
                        e.Handled = true;
                    };
                }
                var controller = new MainController();
                if (elevatedTemp) controller.ConfigureWindowsTemp(elevatedTempDays, elevatedRows);
                if (smoke) return controller.RunSmokeSuite();
                controller.StartBackgroundDiscovery();
                application.Run(controller.Window);
                return 0;
            }
            catch (Exception e)
            {
                if (smoke) File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "smoke-test.txt"), e.ToString(), Encoding.UTF8);
                else MessageBox.Show("Không thể mở ứng dụng.\n" + e.Message, "Dọn dẹp ổ cứng", MessageBoxButton.OK, MessageBoxImage.Error);
                return 1;
            }
        }
    }

    internal sealed partial class MainController
    {
        public Window Window { get; private set; }
        private readonly Cleaner cleaner;
        private readonly Func<bool> administrator;
        private readonly Action<string> accessWarning;
        private readonly CommandRunner commandRunner;
        private readonly RecycleBinService recycleService;
        private readonly OtherRecycleService otherRecycleService;
        private readonly WorkspaceCleaner workspaceCleaner = new WorkspaceCleaner();
        private readonly Func<ProcessStartInfo, bool> elevationLauncher;
        private bool declinedTempElevation;
        private Func<string, string, bool> confirmationProbe;
        private readonly string logDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"CleanSystem\Logs");
        private ScanResult scan;
        private WorkspaceScanResult workspaceScan;
        private CancellationTokenSource cancellation;
        private bool busy;
        private bool busyCanCancel;
        private bool developerMode;
        private bool recycleMode;
        private bool workspaceMode;
        private RecycleBinInfo recycleInfo;
        private Button scanButton, cleanButton, previewButton, cancelButton, guideButton, homeButton, developerButton;
        private Button recycleGroupButton;
        private Button diskRefreshButton, workspaceNavButton;
        private Button recycleNavButton, recycleRefreshButton, recycleEmptyButton, recycleOpenButton;
        private Button workspaceBrowseButton, workspaceScanButton, workspaceSelectAllButton, workspaceClearSelectButton, workspaceCancelButton, workspaceCleanButton;
        private DataGrid groupsGrid, workspaceGrid;
        private ComboBox ageBox, workspaceIdleBox;
        private TextBox workspaceRootBox;
        private CheckBox presentOnlyBox, cleanEmptyDirsBox, selectAllGroupsBox, headerSelectAllBox;
        private bool updatingSelectAll;
        private bool onlyPresent;
        private TextBlock statusText, selectedText, selectedCountText;

        public MainController(Func<bool> adminProbe = null, Action<string> warning = null, RecycleBinService recycleOperations = null, Func<ProcessStartInfo, bool> elevatedLauncher = null, OtherRecycleService otherRecycle = null)
        {
            elevationLauncher = elevatedLauncher ?? (info => { using (var process = Process.Start(info)) return process != null; });
            recycleService = recycleOperations ?? new RecycleBinService();
            otherRecycleService = otherRecycle ?? new OtherRecycleService();
            administrator = adminProbe ?? WindowsUpdateCache.IsAdministrator;
            // Defer CLI subprocess probes until after the window renders; share a single Cleaner with CommandRunner.
            cleaner = new Cleaner(administrator, true);
            commandRunner = new CommandRunner(cleaner);
            accessWarning = warning ?? (message => MessageBox.Show(Window, message, "Cần quyền quản trị", MessageBoxButton.OK, MessageBoxImage.Warning));
            using (Stream source = Assembly.GetExecutingAssembly().GetManifestResourceStream("CleanSystem.MainWindow.xaml"))
                Window = (Window)XamlReader.Load(source);
            scanButton = Find<Button>("ScanButton"); cleanButton = Find<Button>("CleanButton");
            previewButton = Find<Button>("PreviewButton"); cancelButton = Find<Button>("CancelButton");
            guideButton = Find<Button>("GuideButton"); homeButton = Find<Button>("HomeButton"); developerButton = Find<Button>("DeveloperButton");
            recycleGroupButton = Find<Button>("RecycleGroupButton");
            workspaceNavButton = Find<Button>("WorkspaceNavButton");
            diskRefreshButton = Find<Button>("DiskRefreshButton");
            recycleNavButton = Find<Button>("RecycleNavButton"); recycleRefreshButton = Find<Button>("RecycleRefreshButton");
            recycleEmptyButton = Find<Button>("RecycleEmptyButton"); recycleOpenButton = Find<Button>("RecycleOpenButton");
            groupsGrid = Find<DataGrid>("GroupsGrid"); ageBox = Find<ComboBox>("AgeBox");
            presentOnlyBox = Find<CheckBox>("PresentOnlyBox"); cleanEmptyDirsBox = Find<CheckBox>("CleanEmptyDirsBox");
            selectAllGroupsBox = Find<CheckBox>("SelectAllGroupsBox");
            headerSelectAllBox = new CheckBox
            {
                IsThreeState = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Chọn hoặc bỏ chọn tất cả các thư mục có thể dọn"
            };
            Find<DataGridTemplateColumn>("SelectionColumn").Header = headerSelectAllBox;
            statusText = Find<TextBlock>("StatusText"); selectedText = Find<TextBlock>("SelectedText"); selectedCountText = Find<TextBlock>("SelectedCountText");

            workspaceRootBox = Find<TextBox>("WorkspaceRootBox");
            workspaceIdleBox = Find<ComboBox>("WorkspaceIdleBox");
            workspaceGrid = Find<DataGrid>("WorkspaceGrid");
            workspaceBrowseButton = Find<Button>("WorkspaceBrowseButton");
            workspaceScanButton = Find<Button>("WorkspaceScanButton");
            workspaceSelectAllButton = Find<Button>("WorkspaceSelectAllButton");
            workspaceClearSelectButton = Find<Button>("WorkspaceClearSelectButton");
            workspaceCancelButton = Find<Button>("WorkspaceCancelButton");
            workspaceCleanButton = Find<Button>("WorkspaceCleanButton");

            ResetGroups();
            groupsGrid.PreviewMouseDown += delegate(object sender, System.Windows.Input.MouseButtonEventArgs e) {
                if (busy) return;
                var source = e.OriginalSource as DependencyObject;
                var row = source == null ? null : ItemsControl.ContainerFromElement(groupsGrid, source) as DataGridRow;
                var group = row == null ? null : row.Item as CleanupGroup;
                if (group != null && !CanAccessGroup(group.Id)) { e.Handled = true; WarnGroupAccess(); }
            };
            groupsGrid.SelectionChanged += delegate {
                var group = groupsGrid.SelectedItem as CleanupGroup;
                if (group != null && !CanAccessGroup(group.Id)) { groupsGrid.SelectedItem = null; WarnGroupAccess(); }
                UpdateSelection();
            };
            groupsGrid.AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler(SelectionChanged));
            groupsGrid.AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler(SelectionChanged));
            groupsGrid.AddHandler(Button.ClickEvent, new RoutedEventHandler(async delegate(object sender, RoutedEventArgs e) {
                var button = e.OriginalSource as Button;
                var group = button == null ? null : button.DataContext as CleanupGroup;
                if (button == null || group == null || !developerMode || !group.IsDeveloper) return;
                if (Object.Equals(button.Tag, "run-group"))
                {
                    e.Handled = true;
                    if (group.CanRunCommand) await RunCommandAsync(group.Id);
                    else if (group.CanClean) await CleanSingleGroupAsync(group.Id);
                    else { groupsGrid.SelectedItem = group; ShowGuide(); }
                    return;
                }
                if (!Object.Equals(button.Tag, "scan-group")) return;
                e.Handled = true;
                await ScanAsync(group.Id);
            }));

            workspaceGrid.AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler(WorkspaceSelectionChanged));
            workspaceGrid.AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler(WorkspaceSelectionChanged));
            workspaceGrid.AddHandler(Button.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e) {
                var button = e.OriginalSource as Button;
                var artifact = button == null ? null : button.DataContext as WorkspaceArtifact;
                if (button == null || artifact == null || !Object.Equals(button.Tag, "open-project")) return;
                e.Handled = true;
                if (Directory.Exists(artifact.ProjectPath)) Open(artifact.ProjectPath);
                else ShowError("Thư mục dự án không còn tồn tại.");
            }));
            workspaceBrowseButton.Click += delegate { BrowseWorkspaceFolder(); };
            workspaceScanButton.Click += async delegate { await ScanWorkspaceAsync(); };
            workspaceSelectAllButton.Click += delegate { ToggleAllWorkspaceArtifacts(true); };
            workspaceClearSelectButton.Click += delegate { ToggleAllWorkspaceArtifacts(false); };
            workspaceCancelButton.Click += delegate { RequestCancel(); };
            workspaceCleanButton.Click += async delegate { await CleanWorkspaceAsync(); };
            workspaceIdleBox.SelectionChanged += delegate {
                if (busy || !workspaceMode || workspaceScan == null) return;
                workspaceScan = null; workspaceGrid.ItemsSource = null; UpdateWorkspaceSelection();
                Find<TextBlock>("WorkspaceStatusText").Text = "Đã đổi bộ lọc độ cũ dự án. Bấm Quét dự án để cập nhật danh sách.";
            };

            scanButton.Click += async delegate { await ScanAsync(); };
            selectAllGroupsBox.Click += delegate { ToggleSelectAllGroups(); };
            headerSelectAllBox.Click += delegate { ToggleSelectAllGroups(); };
            recycleGroupButton.Click += async delegate { await RecycleSelectedGroupAsync(); };
            diskRefreshButton.Click += delegate { RefreshDisk(); };
            Find<Button>("TempAdminButton").Click += delegate { RequestTempElevation(); };
            cleanButton.Click += async delegate { await CleanAsync(); };
            previewButton.Click += delegate { ShowPreview(); };
            guideButton.Click += delegate { ShowGuide(); };
            cancelButton.Click += delegate { RequestCancel(); };
            ageBox.SelectionChanged += delegate {
                if (busy) return;
                scan = null; ResetGroups(); UpdateSelection();
                statusText.Text = "Đã đổi thời gian giữ file. Quét lại để cập nhật danh sách.";
            };
            presentOnlyBox.Checked += delegate { PresentFilterChanged(); };
            presentOnlyBox.Unchecked += delegate { PresentFilterChanged(); };
            homeButton.Click += delegate { SetMode(false); };
            developerButton.Click += delegate { SetMode(true); };
            workspaceNavButton.Click += delegate { EnterWorkspaceMode(); };
            recycleNavButton.Click += async delegate { if (busy) return; EnterRecycleMode(); await RefreshRecycleAsync(); };
            recycleRefreshButton.Click += async delegate { await RefreshRecycleAsync(); };
            recycleEmptyButton.Click += async delegate { await EmptyRecycleAsync(); };
            recycleOpenButton.Click += delegate {
                try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "shell:RecycleBinFolder") { UseShellExecute = true }); }
                catch (Exception e) { ShowError(e.Message); }
            };
            Find<Button>("StorageButton").Click += delegate { Open("ms-settings:storagesense"); };
            Find<Button>("DeepCleanButton").Click += delegate { RunDeepClean(); };
            Find<Button>("LogButton").Click += delegate { ShowLogHistory(); };
            Find<Button>("ExtensionsButton").Click += delegate { if (!busy) BuildOldExtensionsWindow(new ExtensionCleanup(otherRecycleService), logDirectory).ShowDialog(); };
            Window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (busy)
                {
                    e.Cancel = true;
                    if (recycleMode) { Find<TextBlock>("RecycleStatusText").Text = "Đang chờ Windows hoàn tất. Có thể đóng cửa sổ khi thao tác kết thúc."; return; }
                    if (!busyCanCancel) { statusText.Text = "Đang chờ dọn cache Windows Update và khởi động lại dịch vụ. Đóng cửa sổ sau khi thao tác kết thúc."; return; }
                    RequestCancel();
                    if (workspaceMode) Find<TextBlock>("WorkspaceStatusText").Text = "Đang dừng thao tác. Bạn có thể đóng cửa sổ khi thao tác kết thúc.";
                    else statusText.Text = "Đang dừng thao tác. Bạn có thể đóng cửa sổ khi thao tác kết thúc.";
                }
            };
            RefreshDisk();
            Find<DataGridTemplateColumn>("FolderScanColumn").Visibility = Visibility.Collapsed;
            Find<DataGridTemplateColumn>("RunCommandColumn").Visibility = Visibility.Collapsed;
            UpdateTempElevationNotice();
            UpdateWorkspaceSelection();
        }

        public void StartBackgroundDiscovery()
        {
            Task.Run(() => {
                bool changed = cleaner.CompleteCliDiscovery();
                if (!changed) return;
                Window.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => {
                    if (!busy && scan == null && !recycleMode && !workspaceMode)
                    {
                        bool hadAllSelected;
                        var preserved = SnapshotSelectableStates(groupsGrid.ItemsSource as IEnumerable<CleanupGroup>, out hadAllSelected);
                        ResetGroups();
                        ApplySelectableStates(groupsGrid.ItemsSource as IEnumerable<CleanupGroup>, preserved, hadAllSelected);
                        UpdateSelection();
                    }
                }));
            });
        }

        private void HighlightActiveNav(Button active)
        {
            var navButtons = new[] { homeButton, developerButton, workspaceNavButton, recycleNavButton };
            foreach (var button in navButtons)
            {
                bool isCurrent = Object.ReferenceEquals(button, active);
                button.Background = isCurrent ? new SolidColorBrush(Color.FromRgb(41, 57, 81)) : Brushes.Transparent;
                button.Foreground = isCurrent ? Brushes.White : new SolidColorBrush(Color.FromRgb(180, 192, 212));
            }
        }

        private void UpdateTempElevationNotice()
        {
            var notice = Find<StackPanel>("TempAdminNotice");
            notice.Visibility = !developerMode && !recycleMode && !workspaceMode && !administrator() ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("TempAdminButton").IsEnabled = !busy;
        }

        public void ConfigureWindowsTemp(int days, params string[] rows)
        {
            SetMode(false);
            ageBox.SelectedItem = ageBox.Items.Cast<ComboBoxItem>().Single(item => item.Tag.ToString() == days.ToString(CultureInfo.InvariantCulture));
            foreach (var group in (IEnumerable<CleanupGroup>)groupsGrid.ItemsSource) group.Selected = group.Id == "windows-temp" || rows.Contains(group.Id);
            groupsGrid.Items.Refresh(); UpdateSelection();
            statusText.Text = administrator() ? "Đã mở bằng quyền quản trị. Bấm Quét ổ C để đọc lại các mục đã tích, xem danh sách rồi xác nhận dọn." : "Chưa được cấp quyền quản trị. Có thể quét bằng quyền hiện tại hoặc bấm Cấp quyền quản trị.";
        }

        private bool RequestTempElevation()
        {
            if (busy || developerMode || recycleMode || workspaceMode || administrator()) return false;
            declinedTempElevation = true;
            if (!ConfirmAction("Cấp quyền dọn Windows Temp?", "Một số mục trong C:\\Windows\\Temp, log CBS và memory dump cần quyền quản trị, giống hộp thoại quyền khi bạn xóa bằng File Explorer.\n\nChọn Có để Windows hiện UAC và mở lại ứng dụng bằng quyền quản trị; các mục rác hệ thống đã tích được tích lại. Sau đó quét lại, xem danh sách và xác nhận dọn. Chưa xóa file ở bước cấp quyền.\n\nChọn Không hoặc từ chối UAC để giữ ứng dụng hiện tại và tiếp tục với các file đang có quyền truy cập. Các mục thiếu quyền sẽ được bỏ qua.")) return false;
            try {
                int days = Int32.Parse(((ComboBoxItem)ageBox.SelectedItem).Tag.ToString());
                string[] rows = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource)
                    .Where(group => group.Selected && SystemCleanup.NeedsAdministrator(group.Id)).Select(group => group.Id).ToArray();
                var info = TempElevation.CreateStartInfo(Assembly.GetExecutingAssembly().Location, days,
                    new System.Windows.Interop.WindowInteropHelper(Window).Handle, rows);
                if (!elevationLauncher(info)) { statusText.Text = "Không mở được bản quản trị. Ứng dụng hiện tại vẫn hoạt động."; return false; }
                Window.Close(); return true;
            }
            catch (System.ComponentModel.Win32Exception e) {
                statusText.Text = e.NativeErrorCode == 1223 ? "Bạn chưa cấp quyền quản trị. Tiếp tục bằng quyền hiện tại; bỏ qua các mục thiếu quyền." : "Không mở được bản quản trị: " + e.Message;
            }
            catch (Exception e) { statusText.Text = "Không mở được bản quản trị: " + e.Message; }
            return false;
        }

        private void RunDeepClean()
        {
            if (busy) return;
            if (!ConfirmAction("Dọn sâu Windows?", "Mở PowerShell bằng quyền quản trị và chạy hai lệnh chính thức của Microsoft:\n\n• Delete-DeliveryOptimizationCache: xóa cache chia sẻ bản cập nhật.\n• DISM /StartComponentCleanup: xóa phiên bản thành phần cũ trong WinSxS (có thể mất vài phút; không dùng /ResetBase).\n\nKết quả hiện trong cửa sổ PowerShell, không ghi vào nhật ký của ứng dụng.\n\nChọn Có để tiếp tục.")) return;
            try
            {
                statusText.Text = elevationLauncher(SystemCleanup.CreateDeepCleanStartInfo())
                    ? "Đã mở PowerShell quản trị. Chờ lệnh chạy xong rồi bấm Làm mới để xem dung lượng trống."
                    : "Không mở được PowerShell quản trị.";
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                statusText.Text = e.NativeErrorCode == 1223 ? "Bạn chưa cấp quyền quản trị. Chưa chạy lệnh nào." : "Không mở được PowerShell quản trị: " + e.Message;
            }
            catch (Exception e) { statusText.Text = "Không mở được PowerShell quản trị: " + e.Message; }
        }

        private void ResetGroups()
        {
            cleaner.RefreshEnvironment();
            var groups = cleaner.NewGroups().Where(g => g.IsDeveloper == developerMode)
                .Where(g => !onlyPresent || g.Applicable).ToList();
            foreach (var group in groups) if (!CanAccessGroup(group.Id)) group.State = "Cần Run as administrator · không được truy cập";
            groupsGrid.ItemsSource = groups;
        }

        private void PresentFilterChanged()
        {
            if (busy || recycleMode || workspaceMode) return;
            onlyPresent = presentOnlyBox.IsChecked == true;
            scan = null; ResetGroups(); UpdateSelection();
            statusText.Text = onlyPresent
                ? "Đang chỉ hiện mục có thư mục hoặc công cụ trên máy này. Quét lại để đo dung lượng."
                : "Đang hiện tất cả các mục. Quét lại để đo dung lượng.";
        }

        private bool CanAccessGroup(string groupId) { return groupId != WindowsUpdateCache.GroupId || administrator(); }
        private void WarnGroupAccess()
        {
            statusText.Text = "Windows Update · Download bị khóa. Mở ứng dụng bằng Run as administrator.";
            accessWarning(WindowsUpdateCache.AccessWarning);
        }
        private bool RequireGroupAccess(string groupId)
        {
            if (CanAccessGroup(groupId)) return true;
            WarnGroupAccess(); return false;
        }

        public void SetMode(bool developer)
        {
            if (busy) return;
            recycleMode = false; workspaceMode = false;
            Find<Grid>("RecyclePage").Visibility = Visibility.Collapsed;
            Find<Grid>("WorkspacePage").Visibility = Visibility.Collapsed;
            Find<Grid>("CleanupPage").Visibility = Visibility.Visible;
            developerMode = developer; scan = null; ResetGroups(); UpdateSelection();
            HighlightActiveNav(developer ? developerButton : homeButton);
            Find<TextBlock>("PageLabel").Text = developer ? "OTHER  /  TỰ ĐỘNG THEO MÁY" : "DỌN DẸP  /  Ổ C";
            Find<TextBlock>("PageTitle").Text = developer ? "Biết dữ liệu nào đang chiếm chỗ." : "Thêm chỗ trống. Bớt file tạm.";
            Find<TextBlock>("PageSubtitle").Text = developer ? "Tự động phát hiện thư mục công cụ, ứng dụng và cache thực tế trên ổ C của máy này." : "Xem dung lượng có thể dọn trước khi quyết định xóa.";
            Find<TextBlock>("ListTitle").Text = developer ? "Dữ liệu Other phát hiện trên máy" : "Chọn nhóm cần dọn";
            Find<TextBlock>("ListSubtitle").Text = developer ? "Bấm Quét Other để tự xếp mục lớn nhất lên đầu; dọn phần cache an toàn, chạy lệnh CLI hoặc đưa vào Thùng rác." : "File tạm được chọn sẵn. Báo cáo lỗi, cache đồ họa và rác hệ thống là tùy chọn.";
            Find<TextBlock>("SafetyText").Text = developer ? "Dọn hàng loạt (Chọn tất cả → Dọn mục đã chọn →) chỉ xóa các phần cache an toàn và bỏ qua cấu hình/dữ liệu người dùng. Nút Thùng rác dùng Shell IFileOperation có thể khôi phục (bị chặn nếu mục vượt dung lượng Thùng rác). Chạy lệnh CLI luôn xác nhận đích trước khi chạy." : "Chỉ dọn các thư mục tạm cho phép trên ổ C. Bỏ qua file đang dùng và đường dẫn liên kết. Không đụng tới Downloads, tài liệu, Registry hay file hệ thống.";
            scanButton.Content = developer ? "Quét Other" : "Quét ổ C";
            cleanEmptyDirsBox.Visibility = developer ? Visibility.Collapsed : Visibility.Visible;
            recycleGroupButton.Visibility = developer ? Visibility.Visible : Visibility.Collapsed;
            UpdateTempElevationNotice();
            Find<DataGridTemplateColumn>("FolderScanColumn").Visibility = developer ? Visibility.Visible : Visibility.Collapsed;
            Find<DataGridTemplateColumn>("RunCommandColumn").Visibility = developer ? Visibility.Visible : Visibility.Collapsed;
            statusText.Text = developer ? "Danh sách tự động phát hiện theo máy này. Bấm Quét Other để đo dung lượng và xếp mục tốn nhiều GB nhất lên đầu." : "Sẵn sàng. Bấm Quét ổ C để bắt đầu.";
        }

        public void EnterWorkspaceMode()
        {
            if (busy) return;
            recycleMode = false; workspaceMode = true; scan = null;
            Find<Grid>("CleanupPage").Visibility = Visibility.Collapsed;
            Find<Grid>("RecyclePage").Visibility = Visibility.Collapsed;
            Find<Grid>("WorkspacePage").Visibility = Visibility.Visible;
            HighlightActiveNav(workspaceNavButton);
            UpdateTempElevationNotice();
            UpdateWorkspaceSelection();
        }

        private T Find<T>(string name) where T : class
        {
            T result = Window.FindName(name) as T;
            if (result == null) throw new InvalidOperationException("Missing UI control: " + name);
            return result;
        }

        private void RefreshDisk()
        {
            try
            {
                var drive = new DriveInfo(@"C:\");
                Find<TextBlock>("FreeText").Text = Format.Bytes(drive.AvailableFreeSpace);
                Find<TextBlock>("DiskText").Text = Format.Bytes(drive.TotalSize - drive.TotalFreeSpace) + " đã dùng / " + Format.Bytes(drive.TotalSize);
                var bar = Find<ProgressBar>("DiskBar");
                bar.Value = (drive.TotalSize - drive.TotalFreeSpace) * 100.0 / drive.TotalSize;
                bar.Foreground = new SolidColorBrush(bar.Value > 90 ? Color.FromRgb(214, 110, 57) : Color.FromRgb(83, 143, 208));
            }
            catch (Exception) { Find<TextBlock>("FreeText").Text = "Không đọc được"; Find<TextBlock>("DiskText").Text = "Kiểm tra ổ C trong File Explorer."; }
        }

        private void SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (updatingSelectAll || Object.ReferenceEquals(e.OriginalSource, headerSelectAllBox)) return;
            Window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(UpdateSelection));
        }

        private void WorkspaceSelectionChanged(object sender, RoutedEventArgs e)
        {
            Window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(UpdateWorkspaceSelection));
        }

        private List<FileCandidate> AllGroupCandidates()
        {
            if (scan == null) return new List<FileCandidate>();
            return scan.Groups.Where(g => g.Selected && g.CanClean && g.IsDeveloper == developerMode).SelectMany(g => g.Files).ToList();
        }

        private List<FileCandidate> SelectedFiles()
        {
            return AllGroupCandidates().Where(f => f.Included).ToList();
        }

        private void UpdateSelection()
        {
            var files = SelectedFiles();
            var allCandidates = AllGroupCandidates();
            selectedText.Text = scan == null ? "—" : Format.Bytes(files.Sum(f => f.Length));
            int excluded = allCandidates.Count - files.Count;
            selectedCountText.Text = scan == null
                ? (developerMode ? "Quét để đo cache và dữ liệu" : "Quét để tìm file tạm")
                : files.Count.ToString("N0") + " file được chọn" + (excluded > 0 ? " (đã giữ lại " + excluded.ToString("N0") + " file)" : " trong các nhóm đã chọn");
            Find<TextBlock>("EstimateText").Text = developerMode && scan != null
                ? "Đã đo: " + Format.Bytes(scan.NonOverlappingMeasuredBytes()) + (scan.Groups.Any(g => g.Partial) ? " (một phần)" : "")
                : "Ước tính theo kích thước file";
            bool hasEmptyDirOption = !developerMode && cleanEmptyDirsBox.IsChecked == true && scan != null && !scan.Canceled &&
                scan.Groups.Any(g => g.Selected && g.CanClean && g.Rule == CleanupRule.Temporary);
            cleanButton.IsEnabled = !busy && scan != null && !scan.Canceled && (files.Count > 0 || hasEmptyDirOption);
            previewButton.IsEnabled = !busy && allCandidates.Count > 0;
            var selectedRow = groupsGrid.SelectedItem as CleanupGroup;
            recycleGroupButton.IsEnabled = !busy && developerMode && selectedRow != null && selectedRow.CanRecycle;
            SyncSelectAllCheckBoxes();
        }

        private List<CleanupGroup> SelectableGroups()
        {
            var source = groupsGrid.ItemsSource as IEnumerable<CleanupGroup>;
            if (source == null) return new List<CleanupGroup>();
            return source.Where(g => g.CanClean && CanAccessGroup(g.Id) && !SystemCleanup.IsDiagnosticDump(g.Id)).ToList();
        }

        private Dictionary<string, bool> SnapshotSelectableStates(IEnumerable<CleanupGroup> groups, out bool hadAllSelected)
        {
            var states = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            if (groups != null)
            {
                foreach (var group in groups)
                    if (group.CanClean && CanAccessGroup(group.Id))
                        states[group.Id] = group.Selected;
            }
            hadAllSelected = states.Count > 0 && states.Where(s => !SystemCleanup.IsDiagnosticDump(s.Key)).All(s => s.Value);
            return states;
        }

        private void ApplySelectableStates(IEnumerable<CleanupGroup> groups, Dictionary<string, bool> states, bool selectNewIfAllWereSelected)
        {
            if (groups == null || states == null) return;
            foreach (var group in groups)
            {
                if (!group.CanClean || !CanAccessGroup(group.Id)) { group.Selected = false; continue; }
                bool wasSelected;
                if (states.TryGetValue(group.Id, out wasSelected))
                    group.Selected = wasSelected;
                else if (selectNewIfAllWereSelected && !SystemCleanup.IsDiagnosticDump(group.Id))
                    group.Selected = true;
            }
        }

        private void SyncSelectAllCheckBoxes()
        {
            if (selectAllGroupsBox == null || headerSelectAllBox == null) return;
            var selectable = SelectableGroups();
            bool? state = false;
            if (selectable.Count > 0)
            {
                int selectedCount = selectable.Count(g => g.Selected);
                if (selectedCount == selectable.Count) state = true;
                else if (selectedCount > 0) state = null;
            }
            updatingSelectAll = true;
            try
            {
                selectAllGroupsBox.IsChecked = state;
                headerSelectAllBox.IsChecked = state;
            }
            finally { updatingSelectAll = false; }
            bool canToggle = !busy && selectable.Count > 0;
            selectAllGroupsBox.IsEnabled = canToggle;
            headerSelectAllBox.IsEnabled = canToggle;
        }

        internal void ToggleSelectAllGroups()
        {
            if (busy) { SyncSelectAllCheckBoxes(); return; }
            var selectable = SelectableGroups();
            if (selectable.Count == 0)
            {
                SyncSelectAllCheckBoxes();
                statusText.Text = developerMode
                    ? "Chưa có mục Other nào thuộc nhóm cache an toàn để chọn."
                    : "Chưa có thư mục tạm nào có thể chọn trong chế độ hiển thị hiện tại.";
                return;
            }
            bool selectAll = !selectable.All(g => g.Selected);
            // Clearing also clears hand-ticked dumps; selecting leaves them as they are.
            foreach (var group in selectAll ? selectable : ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).Where(g => g.CanClean)) group.Selected = selectAll;
            groupsGrid.Items.Refresh();
            UpdateSelection();
            if (selectAll)
                statusText.Text = scan == null
                    ? "Đã chọn tất cả " + selectable.Count.ToString("N0") + " thư mục có thể dọn. Bấm " + (developerMode ? "Quét Other" : "Quét ổ C") + " để đo dung lượng."
                    : "Đã chọn tất cả " + selectable.Count.ToString("N0") + " thư mục có thể dọn. Bấm Xem danh sách hoặc Dọn mục đã chọn →.";
            else
                statusText.Text = "Đã bỏ chọn tất cả các thư mục.";
        }

        private void SetBusy(bool value, bool cancellable = true)
        {
            busy = value; busyCanCancel = value && cancellable;
            scanButton.IsEnabled = !value; ageBox.IsEnabled = !value; groupsGrid.IsEnabled = !value;
            presentOnlyBox.IsEnabled = !value; cleanEmptyDirsBox.IsEnabled = !value;
            if (selectAllGroupsBox != null) selectAllGroupsBox.IsEnabled = !value && SelectableGroups().Count > 0;
            if (headerSelectAllBox != null) headerSelectAllBox.IsEnabled = !value && SelectableGroups().Count > 0;
            recycleGroupButton.IsEnabled = !value && developerMode && (groupsGrid.SelectedItem as CleanupGroup) != null && ((CleanupGroup)groupsGrid.SelectedItem).CanRecycle;
            homeButton.IsEnabled = !value; developerButton.IsEnabled = !value; workspaceNavButton.IsEnabled = !value; guideButton.IsEnabled = !value;
            recycleNavButton.IsEnabled = !value; recycleRefreshButton.IsEnabled = !value; recycleOpenButton.IsEnabled = !value;
            Find<Button>("LogButton").IsEnabled = !value;
            Find<Button>("DeepCleanButton").IsEnabled = !value;
            Find<Button>("ExtensionsButton").IsEnabled = !value;
            workspaceRootBox.IsEnabled = !value; workspaceBrowseButton.IsEnabled = !value; workspaceIdleBox.IsEnabled = !value;
            workspaceScanButton.IsEnabled = !value; workspaceGrid.IsEnabled = !value;
            Find<ProgressBar>("RecycleProgress").Visibility = value && recycleMode ? Visibility.Visible : Visibility.Collapsed;
            cancelButton.Visibility = value && cancellable && !workspaceMode && !recycleMode ? Visibility.Visible : Visibility.Collapsed;
            cancelButton.IsEnabled = value && cancellable;
            workspaceCancelButton.Visibility = value && cancellable && workspaceMode ? Visibility.Visible : Visibility.Collapsed;
            workspaceCancelButton.IsEnabled = value && cancellable;
            UpdateSelection(); UpdateRecycleInfo(); UpdateWorkspaceSelection();
            UpdateTempElevationNotice();
        }

        private void RequestCancel()
        {
            if (!busyCanCancel) return;
            if (cancellation != null) cancellation.Cancel();
            cancelButton.IsEnabled = false;
            workspaceCancelButton.IsEnabled = false;
            if (workspaceMode) Find<TextBlock>("WorkspaceStatusText").Text = "Đang dừng sau mục hiện tại…";
            else statusText.Text = "Đang dừng sau mục hiện tại…";
        }

        private async Task ScanAsync(string groupId = null)
        {
            if (busy) return;
            bool singleFolder = groupId != null;
            var displayedGroups = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).ToList();
            var target = singleFolder ? displayedGroups.FirstOrDefault(g => g.Id == groupId && g.IsDeveloper) : null;
            if (singleFolder && (!developerMode || target == null)) return;
            if (singleFolder && !RequireGroupAccess(groupId)) return;
            if (!developerMode && !administrator() && !declinedTempElevation && displayedGroups.Any(group => group.Selected && (group.Id == "windows-temp" || SystemCleanup.NeedsAdministrator(group.Id))))
                if (RequestTempElevation()) return;
            Dictionary<string, bool> preservedSelection = null;
            bool hadAllSelected = false;
            if (!singleFolder)
            {
                preservedSelection = SnapshotSelectableStates(displayedGroups, out hadAllSelected);
                scan = null; ResetGroups();
                ApplySelectableStates(groupsGrid.ItemsSource as IEnumerable<CleanupGroup>, preservedSelection, hadAllSelected);
            }
            cancellation = new CancellationTokenSource(); SetBusy(true);
            int days = Int32.Parse(((ComboBoxItem)ageBox.SelectedItem).Tag.ToString());
            string scope = singleFolder ? target.Name : developerMode ? "Other" : "ổ C";
            statusText.Text = "Đang quét " + scope + "…";
            var operation = cancellation;
            var progress = new Progress<int>(count => { if (busy && Object.ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested) statusText.Text = "Đang quét " + scope + " · " + count.ToString("N0") + " mục đã kiểm tra…"; });
            try
            {
                var update = await Task.Run(() => {
                    cleaner.CompleteCliDiscovery();
                    return cleaner.Scan(days, operation.Token, count => ((IProgress<int>)progress).Report(count), developerMode, groupId);
                });
                if (update.Canceled) foreach (var group in update.Groups) group.Files.Clear();
                scan = singleFolder ? ScanResult.MergeFolderScan(displayedGroups, update, groupId) : update;
                if (!singleFolder && preservedSelection != null)
                    ApplySelectableStates(scan.Groups, preservedSelection, hadAllSelected);
                if (!singleFolder && onlyPresent)
                    scan.Groups = scan.Groups.Where(g => g.Measured || g.Applicable).ToList();
                if (!singleFolder && developerMode && !update.Canceled)
                    scan.Groups = scan.Groups.OrderByDescending(g => g.SortableTotalBytes).ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
                groupsGrid.ItemsSource = scan.Groups;
                if (singleFolder) groupsGrid.SelectedItem = scan.Groups.First(g => g.Id == groupId);
                statusText.Text = (update.Canceled ? "Đã dừng quét " + scope + ". Quét lại mục này trước khi dọn." : update.Limited ? "Có nhóm đạt giới hạn quét; kết quả chỉ là một phần." : "Quét xong " + scope + ".") +
                    " Đã kiểm tra " + update.Inspected.ToString("N0") + " mục; bỏ qua " + update.Skipped.ToString("N0") + " mục mới, được bảo vệ hoặc không truy cập được. " + (developerMode ? "Chọn dòng để xem Cách dọn." : "");
            }
            catch (Exception e)
            {
                if (singleFolder)
                {
                    var failedGroup = cleaner.NewGroups().First(g => g.Id == groupId);
                    failedGroup.State = "Quét không hoàn tất · hãy thử lại";
                    scan = ScanResult.MergeFolderScan(displayedGroups, new ScanResult { Groups = new List<CleanupGroup> { failedGroup }, CutoffUtc = days == 0 ? DateTime.MaxValue : DateTime.UtcNow.AddDays(-days) }, groupId);
                    groupsGrid.ItemsSource = scan.Groups;
                }
                else { scan = null; ResetGroups(); }
                statusText.Text = "Quét " + scope + " không hoàn tất: " + e.Message;
            }
            finally { SetBusy(false); cancellation.Dispose(); cancellation = null; RefreshDisk(); }
        }

        private async Task CleanAsync()
        {
            if (busy || scan == null || scan.Canceled) return;
            var files = SelectedFiles();
            bool cleanEmptyDirs = !developerMode && cleanEmptyDirsBox.IsChecked == true;
            var emptyDirRoots = cleanEmptyDirs
                ? scan.Groups.Where(g => g.Selected && g.CanClean && !g.IsDeveloper && g.Rule == CleanupRule.Temporary).Select(g => g.Root).ToList()
                : new List<string>();
            if (files.Count == 0 && emptyDirRoots.Count == 0) return;
            string groupNames = String.Join("\n", scan.Groups.Where(g => g.Selected && (g.Count > 0 || cleanEmptyDirs)).Select(g => "• " + g.Name + " — " + g.Count.ToString("N0") + " file (" + g.SizeText + ")"));
            string message = "Xóa vĩnh viễn " + files.Count.ToString("N0") + " file, tổng kích thước " + Format.Bytes(files.Sum(f => f.Length)) +
                (cleanEmptyDirs ? " (kèm xóa các thư mục con rỗng)" : "") + "?\n\n" +
                groupNames + "\n\nCác file này không được chuyển vào Thùng rác. File đang dùng hoặc thay đổi sau khi quét sẽ bị bỏ qua.\n\nChọn Có để bắt đầu.";
            if (scan.CutoffUtc == DateTime.MaxValue) message += "\n\nBạn đã chọn Không giới hạn ngày: danh sách gồm cả file tạm mới tạo. Hãy đóng ứng dụng và trình cài đặt liên quan trước khi dọn.";
            if (developerMode) message += "\n\nXác nhận rằng bạn đã đóng IDE và dừng Gradle/build. Cache đã dọn sẽ cần tạo lại; lần build sau có thể chậm hơn.";
            if (!ConfirmAction("Xác nhận dọn file tạm", message)) return;
            DateTime cutoff = scan.CutoffUtc;
            cancellation = new CancellationTokenSource(); SetBusy(true);
            statusText.Text = "Đang kiểm tra lại và dọn file đã chọn…";
            var operation = cancellation;
            var progress = new Progress<int>(count => { if (busy && Object.ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested) statusText.Text = "Đang dọn · " + count.ToString("N0") + " / " + files.Count.ToString("N0") + " file…"; });
            try
            {
                CleanResult result = await Task.Run(() => cleaner.Clean(files, cutoff, logDirectory, operation.Token, count => ((IProgress<int>)progress).Report(count), cleanEmptyDirs, emptyDirRoots));
                statusText.Text = (result.Canceled ? "Đã dừng." : "Đã hoàn tất lượt dọn.") + " Đã xóa " + result.Deleted.ToString("N0") + " file (" + Format.Bytes(result.Bytes) + ")" +
                    (result.DeletedDirectories > 0 ? ", " + result.DeletedDirectories.ToString("N0") + " thư mục rỗng" : "") +
                    "; bỏ qua " + result.Skipped.ToString("N0") + " file. Quét lại để cập nhật.";
                if (result.Error != null) { statusText.Text += " " + result.Error; ShowError(result.Error); }
                else statusText.Text += " Nhật ký đã lưu.";
            }
            catch (Exception e) { statusText.Text = "Thao tác đã dừng: " + e.Message; ShowError(e.Message); }
            finally
            {
                scan = null; ResetGroups();
                SetBusy(false); cancellation.Dispose(); cancellation = null; RefreshDisk();
            }
        }

        private void BrowseWorkspaceFolder()
        {
            if (busy) return;
            try
            {
                var owner = new System.Windows.Interop.WindowInteropHelper(Window).Handle;
                string picked = NativeFolderDialog.PickFolder(owner, "Chọn thư mục chứa các dự án lập trình");
                if (!String.IsNullOrWhiteSpace(picked))
                {
                    workspaceRootBox.Text = picked;
                    workspaceScan = null;
                    workspaceGrid.ItemsSource = null;
                    UpdateWorkspaceSelection();
                    Find<TextBlock>("WorkspaceStatusText").Text = "Đã chọn " + picked + ". Bấm Quét dự án để tìm thư mục build.";
                }
            }
            catch (Exception e) { ShowError("Không mở được hộp thoại chọn thư mục: " + e.Message); }
        }

        private void ToggleAllWorkspaceArtifacts(bool select)
        {
            if (busy || workspaceScan == null) return;
            foreach (var item in workspaceScan.Artifacts)
            {
                if (select && item.IsVirtualEnv) continue; // Keep .venv opt-in only.
                item.Selected = select;
            }
            workspaceGrid.Items.Refresh();
            UpdateWorkspaceSelection();
        }

        private void UpdateWorkspaceSelection()
        {
            var totalText = Find<TextBlock>("WorkspaceTotalSizeText");
            var totalCount = Find<TextBlock>("WorkspaceTotalCountText");
            var selectedSize = Find<TextBlock>("WorkspaceSelectedSizeText");
            var selectedCount = Find<TextBlock>("WorkspaceSelectedCountText");

            if (workspaceScan == null)
            {
                totalText.Text = "—";
                totalCount.Text = "Chọn thư mục chứa code rồi bấm Quét dự án";
                selectedSize.Text = "—";
                selectedCount.Text = "Chưa chọn mục nào";
                workspaceSelectAllButton.IsEnabled = false;
                workspaceClearSelectButton.IsEnabled = false;
                workspaceCleanButton.IsEnabled = false;
                return;
            }
            long allBytes = workspaceScan.Artifacts.Sum(a => a.Bytes);
            var chosen = workspaceScan.Artifacts.Where(a => a.Selected).ToList();
            totalText.Text = Format.Bytes(allBytes);
            totalCount.Text = workspaceScan.Artifacts.Count.ToString("N0") + " thư mục build được tìm thấy";
            selectedSize.Text = Format.Bytes(chosen.Sum(a => a.Bytes));
            selectedCount.Text = chosen.Count.ToString("N0") + " thư mục đang chọn";
            workspaceSelectAllButton.IsEnabled = !busy && workspaceScan.Artifacts.Count > 0;
            workspaceClearSelectButton.IsEnabled = !busy && chosen.Count > 0;
            workspaceCleanButton.IsEnabled = !busy && !workspaceScan.Canceled && chosen.Count > 0;
        }

        private async Task ScanWorkspaceAsync()
        {
            if (busy || !workspaceMode) return;
            string rootInput = (workspaceRootBox.Text ?? "").Trim().Trim('"');
            try { WorkspaceCleaner.ValidateWorkspaceRoot(rootInput); }
            catch (Exception e) { ShowError(e.Message); return; }

            int minIdleDays = Int32.Parse(((ComboBoxItem)workspaceIdleBox.SelectedItem).Tag.ToString());
            workspaceScan = null; workspaceGrid.ItemsSource = null;
            cancellation = new CancellationTokenSource(); SetBusy(true);
            var operation = cancellation;
            var status = Find<TextBlock>("WorkspaceStatusText");
            status.Text = "Đang quét dự án trong " + rootInput + "…";
            var progress = new Progress<string>(msg => { if (busy && workspaceMode && Object.ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested) status.Text = msg; });
            try
            {
                var result = await Task.Run(() => workspaceCleaner.Scan(rootInput, minIdleDays, operation.Token,
                    (dirs, current) => ((IProgress<string>)progress).Report("Đang quét · " + dirs.ToString("N0") + " thư mục · " + current)));
                workspaceScan = result;
                workspaceGrid.ItemsSource = result.Artifacts;
                status.Text = result.Canceled
                    ? "Đã dừng quét dự án. Quét lại trước khi dọn."
                    : "Quét xong " + result.InspectedDirectories.ToString("N0") + " thư mục: tìm thấy " + result.Artifacts.Count.ToString("N0") + " thư mục build" +
                      (minIdleDays > 0 ? " của dự án không sửa ≥ " + minIdleDays + " ngày." : ".");
            }
            catch (Exception e)
            {
                workspaceScan = null; workspaceGrid.ItemsSource = null;
                status.Text = "Không hoàn tất quét dự án: " + e.Message;
            }
            finally { SetBusy(false); cancellation.Dispose(); cancellation = null; }
        }

        private async Task CleanWorkspaceAsync()
        {
            if (busy || !workspaceMode || workspaceScan == null || workspaceScan.Canceled) return;
            var chosen = workspaceScan.Artifacts.Where(a => a.Selected).ToList();
            if (chosen.Count == 0) return;
            string previewLines = String.Join("\n", chosen.Take(12).Select(a => "• " + a.ProjectName + @"\" + a.ArtifactName + " — " + a.SizeText + " (" + a.LastActiveText + ")"));
            if (chosen.Count > 12) previewLines += "\n• … và " + (chosen.Count - 12).ToString("N0") + " thư mục khác";
            string message = "Xóa vĩnh viễn " + chosen.Count.ToString("N0") + " thư mục build/dependency đã chọn, tổng dung lượng " + Format.Bytes(chosen.Sum(a => a.Bytes)) + "?\n\n" +
                previewLines + "\n\nMã nguồn dự án được giữ nguyên; các thư mục build/gói này không qua Thùng rác và sẽ cần cài/build lại khi mở lại dự án. Hãy đóng IDE và terminal đang mở trong các dự án này trước khi chọn Có.";
            if (chosen.Any(a => a.IsVirtualEnv))
                message += "\n\nLưu ý: Danh sách đang chọn có môi trường ảo Python (.venv/venv). Bạn sẽ cần tạo lại môi trường ảo và pip install lại gói.";
            if (!ConfirmAction("Xác nhận dọn thư mục build dự án", message)) return;

            string verifiedRoot = workspaceScan.WorkspaceRoot;
            cancellation = new CancellationTokenSource(); SetBusy(true);
            var operation = cancellation;
            var status = Find<TextBlock>("WorkspaceStatusText");
            status.Text = "Đang dọn các thư mục dự án đã chọn…";
            var progress = new Progress<string>(msg => { if (busy && workspaceMode && Object.ReferenceEquals(cancellation, operation)) status.Text = msg; });
            try
            {
                var result = await Task.Run(() => workspaceCleaner.Clean(verifiedRoot, chosen, logDirectory, operation.Token,
                    (idx, name) => ((IProgress<string>)progress).Report("Đang dọn (" + idx + "/" + chosen.Count + ") · " + name)));
                status.Text = (result.Canceled ? "Đã dừng." : "Hoàn tất dọn dự án.") +
                    " Đã xóa " + result.DeletedFolders.ToString("N0") + " thư mục build (" + Format.Bytes(result.FreedBytes) + ")" +
                    (result.SkippedEntries > 0 ? "; bỏ qua " + result.SkippedEntries.ToString("N0") + " mục đang khóa/bảo vệ." : ".") +
                    " Nhật ký đã lưu; bấm Quét dự án để cập nhật.";
                if (result.Error != null) { status.Text += " " + result.Error; ShowError(result.Error); }
            }
            catch (Exception e) { status.Text = "Lỗi khi dọn dự án: " + e.Message; ShowError(e.Message); }
            finally
            {
                workspaceScan = null; workspaceGrid.ItemsSource = null;
                SetBusy(false); cancellation.Dispose(); cancellation = null; RefreshDisk();
            }
        }

        private void EnterRecycleMode()
        {
            if (busy) return;
            recycleMode = true; workspaceMode = false; scan = null;
            Find<Grid>("CleanupPage").Visibility = Visibility.Collapsed;
            Find<Grid>("WorkspacePage").Visibility = Visibility.Collapsed;
            Find<Grid>("RecyclePage").Visibility = Visibility.Visible;
            HighlightActiveNav(recycleNavButton);
            UpdateTempElevationNotice();
            UpdateRecycleInfo();
        }

        private void UpdateRecycleInfo()
        {
            Find<TextBlock>("RecycleSizeText").Text = recycleInfo == null ? "—" : Format.Bytes(recycleInfo.Bytes);
            Find<TextBlock>("RecycleCountText").Text = recycleInfo == null ? "—" : recycleInfo.Count.ToString("N0") + " mục";
            recycleEmptyButton.IsEnabled = recycleMode && !busy && recycleInfo != null && recycleInfo.Count > 0;
        }

        private async Task RefreshRecycleAsync()
        {
            if (busy || !recycleMode) return;
            recycleInfo = null; SetBusy(true, false);
            Find<TextBlock>("RecycleStatusText").Text = "Đang đọc Thùng rác trên tất cả ổ đĩa…";
            try
            {
                recycleInfo = await recycleService.QueryAsync();
                Find<TextBlock>("RecycleStatusText").Text = recycleInfo.Count == 0 ? "Thùng rác trên tất cả ổ đĩa đang trống." : "Đã cập nhật Thùng rác trên tất cả ổ đĩa. Mở Thùng rác để kiểm tra hoặc khôi phục dữ liệu trước khi dọn.";
            }
            catch (Exception e) { Find<TextBlock>("RecycleStatusText").Text = "Không đọc được Thùng rác: " + e.Message; }
            finally { SetBusy(false); }
        }

        private async Task EmptyRecycleAsync()
        {
            if (busy || !recycleMode || recycleInfo == null || recycleInfo.Count == 0) return;
            var approved = recycleInfo;
            string message = "Xóa vĩnh viễn toàn bộ " + approved.Count.ToString("N0") + " mục trong Thùng rác trên tất cả ổ đĩa của tài khoản hiện tại?\n\n" +
                "Tổng kích thước Windows báo cáo: " + Format.Bytes(approved.Bytes) + ".\n\n" +
                "Hãy khôi phục các mục cần giữ trước khi dọn. Không áp dụng ngưỡng tuổi file. Khi một mục cần quyền xóa, chọn Có để cho phép hoặc Không để giữ mục đó và tiếp tục. File không xóa được sẽ được bỏ qua. Thao tác này không có nút Dừng và không thể khôi phục bằng Thùng rác sau khi hoàn tất.";
            if (!ConfirmAction("Xác nhận dọn Thùng rác · Tất cả ổ đĩa", message)) return;
            SetBusy(true, false);
            Find<TextBlock>("RecycleStatusText").Text = "Windows đang dọn Thùng rác trên tất cả ổ đĩa. Đợi thao tác hoàn tất…";
            try
            {
                var owner = new System.Windows.Interop.WindowInteropHelper(Window).Handle;
                var progress = new Progress<RecycleBinProgress>(update => {
                    if (!busy || !recycleMode) return;
                    Find<TextBlock>("RecycleStatusText").Text = "Đang dọn: " + (update.Deleted + update.Skipped).ToString("N0") + "/" + update.Total.ToString("N0") +
                        " mục · Đã xóa " + update.Deleted.ToString("N0") + " · Bỏ qua " + update.Skipped.ToString("N0") +
                        (update.Current == null ? "" : " · " + update.Current);
                });
                var result = await recycleService.EmptyAsync(approved, logDirectory, item => Window.Dispatcher.Invoke(() =>
                    ConfirmAction("Cho phép xóa mục trong Thùng rác?", "Mục này cần quyền để xóa:\n\n" + item.Name +
                        "\n\nChọn Có để cho phép Windows thử xóa mục này. Windows có thể hỏi quyền quản trị. Chọn Không để giữ mục này và tiếp tục dọn các mục còn lại.")),
                    update => ((IProgress<RecycleBinProgress>)progress).Report(update), owner);
                ShowRecycleResult(result);
                if (result.Error != null) ShowError(result.Error);
            }
            catch (Exception e) { recycleInfo = null; Find<TextBlock>("RecycleStatusText").Text = "Không hoàn tất việc dọn: " + e.Message; }
            finally { SetBusy(false); RefreshDisk(); }
        }

        private void ShowRecycleResult(RecycleBinResult result)
        {
            recycleInfo = result.After;
            string summary = "Đã xóa " + result.Deleted.ToString("N0") + " mục; bỏ qua " + result.Skipped.ToString("N0") + " mục.";
            if (result.Error != null) summary += " Đã dừng: " + result.Error;
            else if (result.Completed) summary += " Thùng rác trên tất cả ổ đĩa đã trống.";
            else if (result.After != null) summary += " Còn " + result.After.Count.ToString("N0") + " mục trong Thùng rác.";
            if (result.LogPath != null) summary += " Nhật ký đã lưu.";
            Find<TextBlock>("RecycleStatusText").Text = summary;
        }

        private async Task CleanSingleGroupAsync(string groupId)
        {
            if (busy || !developerMode) return;
            var currentGroups = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).ToList();
            var target = currentGroups.FirstOrDefault(g => g.Id == groupId && g.IsDeveloper);
            if (target == null || !target.CanClean) return;
            if (!RequireGroupAccess(groupId)) return;

            if (!target.Measured || target.Partial)
            {
                await ScanAsync(groupId);
                if (scan == null) return;
                target = scan.Groups.FirstOrDefault(g => g.Id == groupId);
                if (target == null || scan.Canceled) return;
            }

            var files = target.Files.Where(f => f.Included).ToList();
            if (files.Count == 0)
            {
                statusText.Text = target.Name + ": không có tệp cache nào đủ điều kiện dọn (đã bỏ qua tệp mới hơn ngưỡng tuổi hoặc đang khóa).";
                return;
            }

            string message = "Dọn riêng phần cache an toàn của " + target.Name + "?\n\n" +
                "Đích: " + target.Root + "\n" +
                "Số lượng: " + files.Count.ToString("N0") + " file (" + Format.Bytes(files.Sum(f => f.Length)) + ").\n\n" +
                "File bị khóa, chỉ đọc, cấu hình người dùng hoặc dữ liệu bảo vệ sẽ được giữ lại. Xóa vĩnh viễn, không qua Thùng rác.\n\nChọn Có để bắt đầu.";
            if (!ConfirmAction("Xác nhận dọn cache · " + target.Name, message)) return;

            DateTime cutoff = scan != null ? scan.CutoffUtc : DateTime.MaxValue;
            cancellation = new CancellationTokenSource(); SetBusy(true);
            statusText.Text = "Đang dọn cache · " + target.Name + "…";
            var operation = cancellation;
            var progress = new Progress<int>(count => { if (busy && Object.ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested) statusText.Text = "Đang dọn " + target.Name + " · " + count.ToString("N0") + " / " + files.Count.ToString("N0") + " file…"; });
            try
            {
                CleanResult result = await Task.Run(() => cleaner.Clean(files, cutoff, logDirectory, operation.Token, count => ((IProgress<int>)progress).Report(count)));
                statusText.Text = (result.Canceled ? "Đã dừng." : "Đã dọn xong " + target.Name + ".") +
                    " Đã xóa " + result.Deleted.ToString("N0") + " file (" + Format.Bytes(result.Bytes) + "); bỏ qua " + result.Skipped.ToString("N0") + " file.";
                if (result.Error != null) { statusText.Text += " " + result.Error; ShowError(result.Error); }
                else statusText.Text += " Nhật ký đã lưu.";
            }
            catch (Exception e) { statusText.Text = "Thao tác đã dừng: " + e.Message; ShowError(e.Message); }
            finally
            {
                scan = null; ResetGroups();
                var refreshed = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).FirstOrDefault(g => g.Id == groupId);
                if (refreshed != null) { refreshed.State = "Đã dọn · cần quét lại"; groupsGrid.SelectedItem = refreshed; }
                SetBusy(false); cancellation.Dispose(); cancellation = null; RefreshDisk();
            }
        }

        private async Task RecycleSelectedGroupAsync()
        {
            if (busy || !developerMode) return;
            var group = groupsGrid.SelectedItem as CleanupGroup;
            if (group == null || !group.CanRecycle) return;
            await MoveTargetToRecycleAsync(group.Root, group, group.Measured ? group.TotalBytes : 0L, group.Name);
        }

        private async Task<bool> MoveTargetToRecycleAsync(string targetPath, CleanupGroup ownerGroup, long expectedBytes, string displayName, string overrideLogDirectory = null)
        {
            if (busy) return false;
            string sizeNote = expectedBytes > 0 ? "\nDung lượng ước tính: " + Format.Bytes(expectedBytes) + "." : "";
            string message = "Chuyển thư mục sau vào Thùng rác Windows (có thể khôi phục từ Thùng rác)?\n\n" +
                "Mục: " + displayName + "\nĐường dẫn: " + targetPath + sizeNote + "\n\n" +
                "Cảnh báo: Hãy đóng ứng dụng đang sử dụng thư mục này trước khi thực hiện. Nếu mục quá lớn vượt dung lượng Thùng rác hoặc Thùng rác bị tắt, ứng dụng sẽ tự hủy thao tác để KHÔNG xóa vĩnh viễn ngoài ý muốn.";
            if (!ConfirmAction("Đưa vào Thùng rác · " + displayName, message)) return false;

            SetBusy(true, false);
            statusText.Text = "Đang chuyển vào Thùng rác: " + targetPath + "…";
            try
            {
                var owner = new System.Windows.Interop.WindowInteropHelper(Window).Handle;
                OtherRecycleOutcome outcome = await otherRecycleService.MoveAsync(targetPath, ownerGroup, expectedBytes, overrideLogDirectory ?? logDirectory, owner);
                if (outcome.Moved)
                {
                    statusText.Text = "Đã chuyển " + displayName + " vào Thùng rác. Nhật ký đã lưu.";
                    scan = null; ResetGroups(); RefreshDisk();
                    return true;
                }
                statusText.Text = "Không đưa được vào Thùng rác: " + (outcome.Error ?? "Thao tác bị hủy.");
                ShowError(outcome.Error ?? "Không thể chuyển mục này vào Thùng rác.");
                return false;
            }
            catch (Exception e) { statusText.Text = "Lỗi chuyển vào Thùng rác: " + e.Message; ShowError(e.Message); return false; }
            finally { SetBusy(false); }
        }

        private void ShowGuide()
        {
            var group = groupsGrid.SelectedItem as CleanupGroup;
            if (group == null) { statusText.Text = "Chọn một dòng trong danh sách rồi bấm Cách dọn."; return; }
            if (!RequireGroupAccess(group.Id)) return;
            bool isOtherExisting = group.IsDeveloper && Directory.Exists(group.Root);
            var dialog = new Window { Owner = Window, Title = (group.IsDeveloper ? "Chi tiết & Cách dọn · " : "Cách dọn · ") + group.Name,
                Width = isOtherExisting ? 880 : 720, Height = isOtherExisting ? 680 : 560, MinWidth = 600, MinHeight = 440,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White, FontFamily = new FontFamily("Segoe UI"), FontSize = 14 };
            var outer = new DockPanel { Margin = new Thickness(24) };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
            DockPanel.SetDock(actions, Dock.Bottom); outer.Children.Add(actions);
            var openFolder = new Button { Content = "Mở thư mục", Padding = new Thickness(12, 8, 12, 8) };
            openFolder.Click += delegate { if (Directory.Exists(group.Root)) Open(group.Root); else ShowError("Thư mục không tồn tại hoặc không truy cập được."); }; actions.Children.Add(openFolder);
            if (!String.IsNullOrEmpty(group.Commands))
            {
                var copy = new Button { Content = "Sao chép lệnh", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
                copy.Click += delegate { try { Clipboard.SetText(group.Commands); copy.Content = "Đã sao chép"; } catch (Exception e) { ShowError(e.Message); } }; actions.Children.Add(copy);
            }
            if (!String.IsNullOrEmpty(group.DocumentationUrl))
            {
                var docs = new Button { Content = "Tài liệu chính thức ↗", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
                docs.Click += delegate { Open(group.DocumentationUrl); }; actions.Children.Add(docs);
            }

            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = group.Name, FontSize = 23, FontWeight = FontWeights.SemiBold });
            body.Children.Add(new TextBox { Text = group.Root, IsReadOnly = true, BorderThickness = new Thickness(0), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 10) });
            body.Children.Add(new TextBlock { Text = group.Measured ? "Đã đo " + group.TotalSizeText + " trong " + group.TotalCount.ToString("N0") + " file. " + (group.CanClean ? "Đủ điều kiện dọn cache an toàn: " + group.Count.ToString("N0") + " file (" + group.SizeText + ")." : "Chỉ thống kê; quản lý dữ liệu theo hướng dẫn bên dưới.") : "Chưa đo dung lượng. Các con số không xác định dữ liệu còn cần dùng hay không.", TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = String.IsNullOrEmpty(group.Guidance) ? "Đóng ứng dụng liên quan, quét và xem danh sách trước khi dọn. Mặc định không giới hạn ngày tạo/sửa file. Nếu chọn giữ file mới hơn 1/7/14/30 ngày, file chưa đủ tuổi sẽ được giữ lại. Chỉ file còn nguyên trạng sau khi quét mới được xóa. Xóa vĩnh viễn, không qua Thùng rác." : group.Guidance, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 12), LineHeight = 22 });

            if (isOtherExisting)
            {
                var drillHeader = new TextBlock { Text = "Thành phần bên trong thư mục (tính dung lượng thực tế · không đi qua junction):", FontWeight = FontWeights.SemiBold, FontSize = 13, Margin = new Thickness(0, 6, 0, 6) };
                body.Children.Add(drillHeader);
                var subStatus = new TextBlock { Text = "Đang đo dung lượng các thư mục con…", FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(101, 112, 132)), Margin = new Thickness(0, 0, 0, 8) };
                body.Children.Add(subStatus);

                var subGrid = new DataGrid { Height = 210, IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = true };
                subGrid.Columns.Add(new DataGridTextColumn { Header = "THƯ MỤC CON", Binding = new System.Windows.Data.Binding("Name"), Width = 220, SortMemberPath = "Name" });
                subGrid.Columns.Add(new DataGridTextColumn { Header = "PHÂN LOẠI", Binding = new System.Windows.Data.Binding("Category"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), SortMemberPath = "Category" });
                subGrid.Columns.Add(new DataGridTextColumn { Header = "TỆP", Binding = new System.Windows.Data.Binding("FileCount") { StringFormat = "N0" }, Width = 80, SortMemberPath = "FileCount" });
                subGrid.Columns.Add(new DataGridTextColumn { Header = "DUNG LƯỢNG", Binding = new System.Windows.Data.Binding("SizeText"), Width = 115, SortMemberPath = "Bytes" });
                body.Children.Add(subGrid);

                var subCts = new CancellationTokenSource();
                dialog.Closed += delegate { subCts.Cancel(); subCts.Dispose(); };

                if (group.CanClean)
                {
                    var cleanCacheBtn = new Button { Content = "Dọn riêng phần cache", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0), Background = new SolidColorBrush(Color.FromRgb(255, 240, 228)), BorderBrush = new SolidColorBrush(Color.FromRgb(235, 205, 181)) };
                    cleanCacheBtn.Click += async delegate {
                        dialog.Close();
                        await CleanSingleGroupAsync(group.Id);
                    };
                    actions.Children.Add(cleanCacheBtn);
                }

                var recycleSubBtn = new Button { Content = "Đưa mục con vào Thùng rác", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0), IsEnabled = false,
                    ToolTip = "Chuyển thư mục con đang chọn ở bảng trên vào Thùng rác Windows" };
                subGrid.SelectionChanged += delegate {
                    var selectedSub = subGrid.SelectedItem as OtherSubfolderEntry;
                    recycleSubBtn.IsEnabled = selectedSub != null && selectedSub.IsDirectory && !selectedSub.Protected && !group.ProtectedFromRecycle;
                };
                recycleSubBtn.Click += async delegate {
                    var selectedSub = subGrid.SelectedItem as OtherSubfolderEntry;
                    if (selectedSub == null || !selectedSub.IsDirectory || selectedSub.Protected || group.ProtectedFromRecycle) return;
                    dialog.Close();
                    await MoveTargetToRecycleAsync(selectedSub.FullPath, group, selectedSub.Bytes, group.Name + @"\" + selectedSub.Name);
                };
                actions.Children.Add(recycleSubBtn);

                if (group.CanRecycle)
                {
                    var recycleAllBtn = new Button { Content = "Đưa cả thư mục vào Thùng rác", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
                    recycleAllBtn.Click += async delegate {
                        dialog.Close();
                        await MoveTargetToRecycleAsync(group.Root, group, group.Measured ? group.TotalBytes : 0L, group.Name);
                    };
                    actions.Children.Add(recycleAllBtn);
                }

                Task.Run(() => DynamicOtherDiscovery.InspectSubfolders(group.Id, group.Root, subCts.Token)).ContinueWith(t => {
                    dialog.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => {
                        if (t.IsFaulted || t.IsCanceled) { subStatus.Text = "Không đọc được danh sách thư mục con."; return; }
                        var items = t.Result;
                        subGrid.ItemsSource = items;
                        subStatus.Text = items.Count == 0
                            ? "Thư mục hiện đang trống."
                            : "Tìm thấy " + items.Count.ToString("N0") + " mục con (tổng " + Format.Bytes(items.Sum(i => i.Bytes)) + "). Chọn một thư mục con không được bảo vệ để mở nút đưa vào Thùng rác.";
                    }));
                });
            }

            if (!String.IsNullOrEmpty(group.Commands))
            {
                body.Children.Add(new TextBlock { Text = "Lệnh tham khảo · có thể sao chép", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 0) });
                body.Children.Add(new TextBox { Text = group.Commands, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(12), Margin = new Thickness(0, 8, 0, 0), Background = new SolidColorBrush(Color.FromRgb(240, 244, 248)) });
            }
            outer.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            dialog.Content = outer; dialog.ShowDialog();
        }

        private string ChooseFvmVersion(CleanupGroup group)
        {
            string directory = Path.Combine(group.Root, "versions");
            if (!Directory.Exists(directory)) throw new IOException("Không có thư mục fvm/versions ở vị trí đang thống kê.");
            if (PathPolicy.HasLinkedAncestor(directory)) throw new IOException("Không chọn SDK qua đường dẫn liên kết.");
            var versions = Directory.EnumerateDirectories(directory).Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
                .Select(Path.GetFileName).Where(v => System.Text.RegularExpressions.Regex.IsMatch(v, @"^(?:\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)?|stable|beta|dev|master|main)$")).OrderByDescending(v => v).ToList();
            if (versions.Count == 0) throw new IOException("Không tìm thấy SDK tiêu chuẩn. Các bản fork hoặc cache tùy chỉnh cần quản lý bằng FVM.");
            var dialog = new Window { Owner = Window, Title = "Chọn Flutter SDK cần gỡ", Width = 540, Height = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = new FontFamily("Segoe UI"), FontSize = 14 };
            var body = new StackPanel { Margin = new Thickness(24) };
            body.Children.Add(new TextBlock { Text = "Chọn một SDK đã cài trong " + directory + ". Kiểm tra .fvmrc và phiên bản global của các dự án trước khi gỡ.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) });
            var list = new ComboBox { ItemsSource = versions, SelectedIndex = -1, Padding = new Thickness(8), Margin = new Thickness(0, 0, 0, 20) }; body.Children.Add(list);
            string selected = null;
            var button = new Button { Content = "Tiếp tục · xem lệnh", IsEnabled = false, Padding = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Right };
            list.SelectionChanged += delegate { button.IsEnabled = list.SelectedItem != null; };
            button.Click += delegate { selected = list.SelectedItem as string; dialog.Close(); }; body.Children.Add(button);
            dialog.Content = body; dialog.ShowDialog(); return selected;
        }

        private bool ConfirmCommand(CommandPlan plan, bool preview = false, bool previewAccept = false)
        {
            bool update = plan.Action == CommandAction.WindowsUpdateDownloads;
            string message = "Đích: " + plan.Target + "\n\n" + plan.Description +
                "\n\nXóa vĩnh viễn, không qua Thùng rác. Lựa chọn thời gian giữ file không áp dụng cho lệnh này." +
                (update ? "" : " Dừng giữa chừng không khôi phục được phần đã xóa.") + "\n\nBạn có muốn chạy lệnh này?";
            return ConfirmAction(update ? "Xác nhận dọn cache Windows Update" : "Xác nhận chạy lệnh", message, plan.DisplayCommand, preview ? "preview-confirm-" + plan.GroupId + ".png" : null, previewAccept);
        }

        private bool ConfirmAction(string title, string message, string command = null, string previewFile = null, bool previewAccept = false)
        {
            if (previewFile == null && confirmationProbe != null) return confirmationProbe(title, message);
            var dialog = new Window { Owner = Window, Title = title, Width = 760, Height = 560, MinWidth = 600, MinHeight = 400,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = new FontFamily("Segoe UI"), FontSize = 14, Background = Brushes.White };
            bool confirmed = false;
            var outer = new DockPanel();
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
            DockPanel.SetDock(actions, Dock.Bottom); outer.Children.Add(actions);
            var no = new Button { Content = "Không", IsCancel = true, IsDefault = true, MinWidth = 95, Padding = new Thickness(16, 10, 16, 10) }; actions.Children.Add(no);
            var yes = new Button { Content = "Có", MinWidth = 95, Margin = new Thickness(12, 0, 0, 0), Padding = new Thickness(16, 10, 16, 10) }; actions.Children.Add(yes);
            no.Click += delegate { dialog.Close(); };
            yes.Click += delegate { confirmed = true; dialog.Close(); };
            dialog.Loaded += delegate { no.Focus(); };
            var body = new StackPanel();
            body.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 18) });
            body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 23, Margin = new Thickness(0, 0, 0, 16) });
            if (!String.IsNullOrEmpty(command))
                body.Children.Add(new TextBox { Text = command, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(12), Background = new SolidColorBrush(Color.FromRgb(240, 244, 248)) });
            outer.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            dialog.Content = new Border { Background = Brushes.White, Padding = new Thickness(24), Child = outer };
            if (previewFile != null) return VerifyConfirmationPreview(dialog, yes, no, previewFile, previewAccept, () => confirmed);
            dialog.ShowDialog(); return confirmed;
        }

        private async Task RunCommandAsync(string groupId)
        {
            if (busy || !developerMode) return;
            cleaner.CompleteCliDiscovery();
            var group = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).FirstOrDefault(g => g.Id == groupId);
            if (group == null || !group.CanRunCommand) return;
            if (!RequireGroupAccess(groupId)) return;
            CommandPlan plan;
            try
            {
                string version = null;
                if (group.EffectiveAction == CommandAction.FvmVersion) { version = ChooseFvmVersion(group); if (version == null) return; }
                plan = commandRunner.Prepare(groupId, version);
                if (plan.Action == CommandAction.OpenEditor)
                {
                    string binary = Path.Combine(Path.GetDirectoryName(plan.Executable), "..", groupId == "vscode-extensions" ? "Code.exe" : "Cursor.exe");
                    if (!File.Exists(binary)) throw new IOException("Không tìm thấy file ứng dụng cạnh CLI. Mở trình soạn thảo rồi nhấn Ctrl+Shift+X.");
                    Process.Start(new ProcessStartInfo(Path.GetFullPath(binary)) { UseShellExecute = true });
                    statusText.Text = "Đã mở trình soạn thảo. Nhấn Ctrl+Shift+X, chọn extension rồi Uninstall."; return;
                }
                if (!ConfirmCommand(plan)) return;
            }
            catch (Exception e) { ShowError(e.Message); return; }
            cancellation = new CancellationTokenSource(); var operation = cancellation; SetBusy(true);
            statusText.Text = "Đang chạy lệnh · " + group.Name + "…";
            var progress = new Progress<string>(line => {
                if (busy && Object.ReferenceEquals(cancellation, operation) && !operation.IsCancellationRequested)
                    statusText.Text = "Đang chạy " + group.Name + " · " + (line.Length > 160 ? line.Substring(0, 160) + "…" : line).Replace("\r", " ").Replace("\n", " ");
            });
            CommandResult result = null;
            try
            {
                result = await Task.Run(() => commandRunner.Run(plan, logDirectory, operation.Token, line => ((IProgress<string>)progress).Report(line),
                    () => Window.Dispatcher.Invoke(new Action(() => SetBusy(true, false)))));
                statusText.Text = result.Canceled ? (result.Started ? "Đã dừng cây tiến trình. Dữ liệu đã xóa không được khôi phục; hãy quét lại." : "Đã dừng kiểm tra thư mục; chưa chạy lệnh hoặc xóa dữ liệu.") : result.Error != null ? "Lệnh chưa hoàn tất: " + result.Error : (result.Summary ?? "Lệnh hoàn tất (mã 0).") + " Quét lại thư mục để cập nhật dung lượng.";
            }
            catch (Exception e) { statusText.Text = "Lệnh gặp lỗi: " + e.Message; ShowError(e.Message); }
            finally
            {
                scan = null; ResetGroups();
                var refreshed = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).FirstOrDefault(g => g.Id == groupId);
                if (refreshed != null) { refreshed.State = "Đã chạy lệnh · cần quét lại"; groupsGrid.SelectedItem = refreshed; }
                SetBusy(false); cancellation.Dispose(); cancellation = null; RefreshDisk();
            }
            if (result != null) ShowCommandResult(result);
        }

        private void ShowCommandResult(CommandResult result)
        {
            var dialog = new Window { Owner = Window, Title = "Kết quả chạy lệnh", Width = 860, Height = 620, MinWidth = 600, MinHeight = 400,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = new FontFamily("Segoe UI"), FontSize = 13 };
            var outer = new DockPanel { Margin = new Thickness(20) };
            var header = new TextBlock { Text = (result.Canceled ? "Đã dừng" : result.Error ?? result.Summary ?? "Hoàn tất · mã thoát " + result.ExitCode) + "\nNhật ký: " + (result.LogPath ?? "Chưa tạo nhật ký; lệnh chưa bắt đầu."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) }; DockPanel.SetDock(header, Dock.Top); outer.Children.Add(header);
            outer.Children.Add(new TextBox { Text = result.Output ?? "", IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto });
            dialog.Content = outer; dialog.ShowDialog();
        }

        internal Window BuildPreviewWindow()
        {
            var allCandidates = AllGroupCandidates();
            var preview = new Window { Owner = Window, Title = "Danh sách file dự kiến dọn · Tìm kiếm & chọn lọc", Width = 1060, Height = 660, MinWidth = 760, MinHeight = 460,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White, FontFamily = new FontFamily("Segoe UI"), FontSize = 13 };
            var panel = new DockPanel { Margin = new Thickness(20) };

            var note = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Foreground = new SolidColorBrush(Color.FromRgb(65, 80, 102)) };
            DockPanel.SetDock(note, Dock.Top); panel.Children.Add(note);

            var filterBar = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            var filterLabel = new TextBlock { Text = "Lọc tên / đuôi file:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            DockPanel.SetDock(filterLabel, Dock.Left); filterBar.Children.Add(filterLabel);
            var filterBox = new TextBox { Padding = new Thickness(9, 6, 9, 6), VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = "Nhập tên file, thư mục hoặc đuôi file (ví dụ: .log, .dmp, .tmp, chrome)" };
            filterBar.Children.Add(filterBox);
            DockPanel.SetDock(filterBar, Dock.Top); panel.Children.Add(filterBar);

            var bottomBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var checkFiltered = new Button { Content = "Chọn đang lọc", Padding = new Thickness(12, 8, 12, 8) };
            var uncheckFiltered = new Button { Content = "Bỏ chọn đang lọc", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
            var revealFile = new Button { Content = "Mở vị trí file ↗", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
            bottomBar.Children.Add(checkFiltered); bottomBar.Children.Add(uncheckFiltered); bottomBar.Children.Add(revealFile);
            DockPanel.SetDock(bottomBar, Dock.Bottom); panel.Children.Add(bottomBar);

            var grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = true };
            var checkFactory = new FrameworkElementFactory(typeof(CheckBox));
            var includedBinding = new System.Windows.Data.Binding("Included") { Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged };
            checkFactory.SetBinding(CheckBox.IsCheckedProperty, includedBinding);
            checkFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            checkFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            grid.Columns.Add(new DataGridTemplateColumn { Header = "DỌN", Width = 54, CellTemplate = new DataTemplate { VisualTree = checkFactory }, SortMemberPath = "Included" });
            grid.Columns.Add(new DataGridTextColumn { Header = "NHÓM", Binding = new System.Windows.Data.Binding("GroupName"), Width = 155, IsReadOnly = true, SortMemberPath = "GroupName" });
            grid.Columns.Add(new DataGridTextColumn { Header = "ĐƯỜNG DẪN", Binding = new System.Windows.Data.Binding("Path"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true, SortMemberPath = "Path" });
            grid.Columns.Add(new DataGridTextColumn { Header = "DUNG LƯỢNG", Binding = new System.Windows.Data.Binding("SizeText"), Width = 115, IsReadOnly = true, SortMemberPath = "Length" });
            grid.Columns.Add(new DataGridTextColumn { Header = "SỬA LẦN CUỐI", Binding = new System.Windows.Data.Binding("ModifiedText"), Width = 140, IsReadOnly = true, SortMemberPath = "LastWriteUtc" });

            List<FileCandidate> currentMatches = new List<FileCandidate>();
            Action refreshNote = () => {
                int includedCount = allCandidates.Count(f => f.Included);
                long includedBytes = allCandidates.Where(f => f.Included).Sum(f => f.Length);
                note.Text = "Đang chọn dọn: " + includedCount.ToString("N0") + " / " + allCandidates.Count.ToString("N0") + " file (" + Format.Bytes(includedBytes) + "). " +
                    "Khớp bộ lọc: " + currentMatches.Count.ToString("N0") + " file (hiển thị tối đa 1.000 file lớn nhất). Bỏ dấu tick để giữ lại file cần thiết.";
            };
            Action applyFilter = () => {
                string term = (filterBox.Text ?? "").Trim();
                IEnumerable<FileCandidate> query = allCandidates;
                if (term.Length > 0)
                    query = query.Where(f => f.Path.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0 || f.GroupName.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
                currentMatches = query.OrderByDescending(f => f.Length).ToList();
                grid.ItemsSource = currentMatches.Take(1000).ToList();
                refreshNote();
            };
            Action syncParent = () => {
                refreshNote();
                groupsGrid.Items.Refresh();
                UpdateSelection();
            };

            filterBox.TextChanged += delegate { applyFilter(); };
            grid.AddHandler(CheckBox.CheckedEvent, new RoutedEventHandler(delegate { preview.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, syncParent); }));
            grid.AddHandler(CheckBox.UncheckedEvent, new RoutedEventHandler(delegate { preview.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, syncParent); }));
            checkFiltered.Click += delegate { foreach (var f in currentMatches) f.Included = true; grid.Items.Refresh(); syncParent(); };
            uncheckFiltered.Click += delegate { foreach (var f in currentMatches) f.Included = false; grid.Items.Refresh(); syncParent(); };
            revealFile.Click += delegate {
                var selected = grid.SelectedItem as FileCandidate;
                if (selected == null) { MessageBox.Show(preview, "Hãy chọn một dòng file trong bảng trước.", "Xem danh sách", MessageBoxButton.OK, MessageBoxImage.Information); return; }
                if (!File.Exists(PathPolicy.IOPath(selected.Path))) { MessageBox.Show(preview, "File không còn tồn tại trên ổ đĩa.", "Xem danh sách", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
                try { Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select,\"" + selected.Path + "\"") { UseShellExecute = true }); }
                catch (Exception e) { ShowError(e.Message); }
            };

            applyFilter();
            panel.Children.Add(grid);
            preview.Content = panel;
            return preview;
        }

        private void ShowPreview()
        {
            if (busy || AllGroupCandidates().Count == 0) return;
            BuildPreviewWindow().ShowDialog();
        }

        internal Window BuildOldExtensionsWindow(ExtensionCleanup cleanup, string targetLogDirectory)
        {
            var dialog = new Window { Owner = Window, Title = "Extension bản cũ · VS Code / Cursor", Width = 1040, Height = 640, MinWidth = 800, MinHeight = 440,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White, FontFamily = new FontFamily("Segoe UI"), FontSize = 13 };
            var outer = new DockPanel { Margin = new Thickness(22) };
            var intro = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
                Text = "Liệt kê phiên bản cũ không profile nào dùng và đã có bản mới hơn, cùng các thư mục ẩn trình soạn thảo xóa hoặc cài dở. Extension đang dùng, cài đặt và dữ liệu được giữ nguyên. Các mục được chuyển vào Thùng rác; đóng trình soạn thảo trước khi dọn." };
            DockPanel.SetDock(intro, Dock.Top); outer.Children.Add(intro);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var removeButton = new Button { Content = "Đưa mục đã chọn vào Thùng rác", Padding = new Thickness(12, 8, 12, 8), IsEnabled = false };
            var rescanButton = new Button { Content = "Quét lại", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
            actions.Children.Add(removeButton); actions.Children.Add(rescanButton);
            DockPanel.SetDock(actions, Dock.Bottom); outer.Children.Add(actions);
            var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(status, Dock.Bottom); outer.Children.Add(status);

            var grid = new DataGrid { AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = true };
            var check = new FrameworkElementFactory(typeof(CheckBox));
            check.SetBinding(CheckBox.IsCheckedProperty, new System.Windows.Data.Binding("Selected") { Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
            check.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            grid.Columns.Add(new DataGridTemplateColumn { Header = "CHỌN", Width = 60, CellTemplate = new DataTemplate { VisualTree = check } });
            grid.Columns.Add(new DataGridTextColumn { Header = "ỨNG DỤNG", Binding = new System.Windows.Data.Binding("EditorName"), Width = 100, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "EXTENSION", Binding = new System.Windows.Data.Binding("Id"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "BẢN CŨ", Binding = new System.Windows.Data.Binding("Version"), Width = 130, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "BẢN ĐANG DÙNG", Binding = new System.Windows.Data.Binding("CurrentVersion"), Width = 140, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "DUNG LƯỢNG", Binding = new System.Windows.Data.Binding("SizeText"), Width = 115, IsReadOnly = true, SortMemberPath = "Bytes" });
            outer.Children.Add(grid);
            dialog.Content = outer;

            var items = new List<OldExtensionVersion>();
            var cancel = new CancellationTokenSource();
            bool working = false, removing = false;
            Action updateSelection = () => {
                var selected = items.Where(i => i.Selected).ToList();
                removeButton.IsEnabled = !working && selected.Count > 0;
                status.Text = items.Count == 0 ? "Không có bản extension cũ nào để dọn."
                    : "Đã chọn " + selected.Count.ToString("N0") + " / " + items.Count.ToString("N0") + " bản cũ · " + Format.Bytes(selected.Sum(i => i.Bytes));
            };
            Func<string, Task> reload = async prefix => {
                working = true; removeButton.IsEnabled = false; rescanButton.IsEnabled = false;
                status.Text = prefix + "Đang quét extension…";
                try
                {
                    var result = await Task.Run(() => cleanup.Scan(cancel.Token));
                    items = result.Items; grid.ItemsSource = items;
                    working = false; updateSelection();
                    status.Text = prefix + status.Text + String.Concat(result.Warnings.Select(w => "\nBỏ qua " + w));
                }
                catch (Exception e) { status.Text = prefix + "Không quét được extension: " + e.Message; }
                finally { working = false; rescanButton.IsEnabled = true; }
            };
            grid.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler(delegate { updateSelection(); }));
            rescanButton.Click += async delegate { await reload(""); };
            removeButton.Click += async delegate {
                var selected = items.Where(i => i.Selected).ToList();
                if (working || selected.Count == 0) return;
                var open = selected.Select(i => i.Editor).Distinct().Where(cleanup.IsRunning).Select(editor => editor.Name).ToList();
                if (open.Count > 0) { status.Text = "Đang chạy: " + String.Join(", ", open) + ". Hãy đóng hẳn rồi bấm lại, hoặc bỏ chọn các mục của ứng dụng đó."; return; }
                string list = String.Join("\n", selected.Select(i => "• " + i.EditorName + " · " + i.Id + " " + i.Version + " (" + i.SizeText + ")"));
                if (!ConfirmAction("Đưa extension bản cũ vào Thùng rác?", list + "\n\nTổng " + Format.Bytes(selected.Sum(i => i.Bytes)) + ". Có thể khôi phục từ Thùng rác. Dung lượng chỉ được giải phóng sau khi dọn Thùng rác.")) return;

                working = true; removing = true; removeButton.IsEnabled = false; rescanButton.IsEnabled = false;
                var handle = new System.Windows.Interop.WindowInteropHelper(dialog).Handle;
                int moved = 0; long movedBytes = 0; var errors = new List<string>();
                foreach (var item in selected)
                {
                    status.Text = "Đang chuyển " + item.Id + " " + item.Version + "…";
                    var target = item;
                    try
                    {
                        var outcome = await RecycleBinService.OnSta(() => cleanup.Remove(target, targetLogDirectory, handle));
                        if (outcome.Moved) { moved++; movedBytes += target.Bytes; }
                        else errors.Add(target.Id + " " + target.Version + ": " + outcome.Error);
                    }
                    catch (Exception e) { errors.Add(target.Id + " " + target.Version + ": " + e.Message); }
                }
                string summary = "Đã chuyển " + moved.ToString("N0") + " bản cũ (" + Format.Bytes(movedBytes) + ") vào Thùng rác." +
                    String.Concat(errors.Select(error => "\n" + error)) + "\n";
                await reload(summary);
                removing = false;
                RefreshDisk();
            };
            dialog.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (removing) e.Cancel = true; else cancel.Cancel();
            };
            dialog.Loaded += async delegate { await reload(""); };
            return dialog;
        }

        internal Window BuildLogHistoryWindow(string targetLogDirectory)
        {
            Directory.CreateDirectory(targetLogDirectory);
            var dialog = new Window { Owner = Window, Title = "Nhật ký & Lịch sử dọn dẹp", Width = 1020, Height = 680, MinWidth = 760, MinHeight = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Brushes.White, FontFamily = new FontFamily("Segoe UI"), FontSize = 13 };
            var outer = new DockPanel { Margin = new Thickness(22) };

            var summaryBanner = new Border { Background = new SolidColorBrush(Color.FromRgb(245, 247, 250)), CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 12, 16, 12), Margin = new Thickness(0, 0, 0, 14) };
            var summaryText = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap };
            summaryBanner.Child = summaryText;
            DockPanel.SetDock(summaryBanner, Dock.Top); outer.Children.Add(summaryBanner);

            var bottomActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var openDirBtn = new Button { Content = "Mở thư mục Logs ↗", Padding = new Thickness(12, 8, 12, 8) };
            var refreshBtn = new Button { Content = "Làm mới", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
            var purgeBtn = new Button { Content = "Xóa nhật ký > 90 ngày", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(10, 0, 0, 0) };
            bottomActions.Children.Add(openDirBtn); bottomActions.Children.Add(refreshBtn); bottomActions.Children.Add(purgeBtn);
            DockPanel.SetDock(bottomActions, Dock.Bottom); outer.Children.Add(bottomActions);

            var split = new Grid();
            split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.1, GridUnitType.Star) });
            split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
            split.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star) });

            var historyGrid = new DataGrid { IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false, CanUserSortColumns = true };
            historyGrid.Columns.Add(new DataGridTextColumn { Header = "THỜI GIAN", Binding = new System.Windows.Data.Binding("TimeText"), Width = 155, SortMemberPath = "TimestampUtc" });
            historyGrid.Columns.Add(new DataGridTextColumn { Header = "PHÂN LOẠI", Binding = new System.Windows.Data.Binding("Kind"), Width = 125, SortMemberPath = "Kind" });
            historyGrid.Columns.Add(new DataGridTextColumn { Header = "KẾT QUẢ", Binding = new System.Windows.Data.Binding("Summary"), Width = new DataGridLength(1, DataGridLengthUnitType.Star), SortMemberPath = "Summary" });
            historyGrid.Columns.Add(new DataGridTextColumn { Header = "GIẢI PHÓNG", Binding = new System.Windows.Data.Binding("FreedText"), Width = 115, SortMemberPath = "FreedBytes" });
            historyGrid.Columns.Add(new DataGridTextColumn { Header = "TỆP LOG", Binding = new System.Windows.Data.Binding("FileName"), Width = 220, SortMemberPath = "FileName" });
            Grid.SetRow(historyGrid, 0); split.Children.Add(historyGrid);

            var viewer = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 12,
                Padding = new Thickness(10), Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Text = "Chọn một dòng nhật ký phía trên để xem chi tiết." };
            Grid.SetRow(viewer, 2); split.Children.Add(viewer);

            Action reload = () => {
                var data = LogHistory.Load(targetLogDirectory);
                historyGrid.ItemsSource = data.Entries;
                summaryText.Text = data.TotalRuns == 0
                    ? "Chưa có nhật ký dọn dẹp nào trong " + targetLogDirectory
                    : "Tổng cộng " + data.TotalRuns.ToString("N0") + " lượt thao tác · Đã xóa " + data.TotalDeletedItems.ToString("N0") + " mục · Giải phóng " + Format.Bytes(data.TotalFreedBytes);
                if (data.Entries.Count > 0) historyGrid.SelectedIndex = 0;
                else viewer.Text = "Chưa có tệp nhật ký nào.";
            };
            historyGrid.SelectionChanged += delegate {
                var entry = historyGrid.SelectedItem as LogHistoryEntry;
                if (entry == null) return;
                try { viewer.Text = LogHistory.ReadContent(entry.FilePath); }
                catch (Exception e) { viewer.Text = "Không đọc được tệp nhật ký: " + e.Message; }
            };
            openDirBtn.Click += delegate { Open(targetLogDirectory); };
            refreshBtn.Click += delegate { reload(); };
            purgeBtn.Click += delegate {
                if (!ConfirmAction("Xóa nhật ký cũ hơn 90 ngày?", "Chỉ xóa các tệp nhật ký dọn dẹp do ứng dụng tạo ra trong " + targetLogDirectory + " có thời gian sửa lần cuối cũ hơn 90 ngày.\n\nChọn Có để tiếp tục.")) return;
                int removed = LogHistory.PurgeOldLogs(targetLogDirectory, 90);
                reload();
                MessageBox.Show(dialog, "Đã xóa " + removed.ToString("N0") + " tệp nhật ký cũ.", "Nhật ký dọn dẹp", MessageBoxButton.OK, MessageBoxImage.Information);
            };

            reload();
            outer.Children.Add(split);
            dialog.Content = outer;
            return dialog;
        }

        private void ShowLogHistory()
        {
            if (busy) return;
            try { BuildLogHistoryWindow(logDirectory).ShowDialog(); }
            catch (Exception e) { ShowError(e.Message); }
        }

        private void Open(string target)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
            catch (Exception e) { ShowError("Không mở được: " + e.Message); }
        }

        private void ShowError(string message) { MessageBox.Show(Window, message, "Dọn dẹp ổ cứng", MessageBoxButton.OK, MessageBoxImage.Error); }
    }
}
