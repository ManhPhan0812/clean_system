using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace CleanSystem
{
    internal sealed partial class MainController
    {
        public int RunSmokeSuite()
        {
            // Run the real WPF layout/binding lifecycle without showing a visible window.
            Window.ShowActivated = false;
            Window.ShowInTaskbar = false;
            Window.Opacity = 0;
            Window.Show();
            Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            VerifyInitialUi();
            var content = (FrameworkElement)Window.Content;
            content.UpdateLayout();
            int width = (int)Math.Ceiling(content.ActualWidth), height = (int)Math.Ceiling(content.ActualHeight);
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            byte[] pixel = new byte[4]; bitmap.CopyPixels(new Int32Rect(30, 30, 1, 1), pixel, 4, 0);
            if (pixel[3] == 0) throw new InvalidOperationException("The UI preview is empty.");
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            SavePng(bitmap, Path.Combine(directory, "preview.png"));

            SetMode(true);
            Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            VerifyInitialUi();
            content.UpdateLayout();
            bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            SavePng(bitmap, Path.Combine(directory, "preview-developer.png"));

            VerifyWorkspacePage(directory);
            VerifyPreviewAndLogs(directory);
            VerifyDynamicOtherAndDrillDown(directory);
            VerifyCommandDialogs();
            VerifyAdminAccess();
            VerifyTempElevation();
            VerifyRecyclePage();
            File.WriteAllText(Path.Combine(directory, "smoke-test.txt"), "PASS: XAML loaded, controls bound, window rendered; no scan or deletion performed.", Encoding.UTF8);
            Window.Close();
            return 0;
        }

        private static void SavePng(BitmapSource bitmap, string path)
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path)) encoder.Save(stream);
        }

        private bool VerifyConfirmationPreview(Window dialog, Button yes, Button no, string previewFile, bool previewAccept, Func<bool> getConfirmed)
        {
            dialog.ShowActivated = false; dialog.ShowInTaskbar = false; dialog.Opacity = 0; dialog.Show();
            dialog.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            if (getConfirmed() || !yes.IsEnabled || !no.IsEnabled || !no.IsDefault || !no.IsCancel || yes.IsDefault)
                throw new InvalidOperationException("Yes/No confirmation has incorrect defaults.");
            if (VisualChild<CheckBox>(dialog) != null) throw new InvalidOperationException("Confirmation still requires a checkbox.");
            var text = VisualChild<TextBox>(dialog);
            if (text != null && !text.IsReadOnly) throw new InvalidOperationException("Confirmation still requires text input.");
            var content = (FrameworkElement)dialog.Content; content.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            SavePng(bitmap, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, previewFile));
            (previewAccept ? yes : no).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (getConfirmed() != previewAccept) throw new InvalidOperationException("Confirmation did not return the selected Yes/No result.");
            return getConfirmed();
        }

        public void VerifyInitialUi()
        {
            if (((ComboBoxItem)ageBox.SelectedItem).Tag.ToString() != "0" ||
                !ageBox.Items.Cast<ComboBoxItem>().Any(item => item.Tag.ToString() == "7"))
                throw new InvalidOperationException("Unlimited age must be the default and optional age retention must remain available.");
            if (!diskRefreshButton.IsVisible || !diskRefreshButton.IsEnabled) throw new InvalidOperationException("Disk refresh button is unavailable on this page.");
            if (!groupsGrid.CanUserSortColumns) throw new InvalidOperationException("Main GroupsGrid must allow sorting by size.");
            if (cleanEmptyDirsBox.Visibility != (developerMode ? Visibility.Collapsed : Visibility.Visible))
                throw new InvalidOperationException("Empty-directory checkbox visibility does not match mode.");
            var previousGroups = groupsGrid.ItemsSource; var previousScan = scan;
            Find<TextBlock>("FreeText").Text = "Chưa cập nhật";
            diskRefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (Find<TextBlock>("FreeText").Text == "Chưa cập nhật" || !Object.ReferenceEquals(previousGroups, groupsGrid.ItemsSource) || !Object.ReferenceEquals(previousScan, scan))
                throw new InvalidOperationException("Disk refresh did not update capacity or unexpectedly rescanned folders.");
            if (cleanButton.IsEnabled || previewButton.IsEnabled) throw new InvalidOperationException("Cleanup must be disabled before a scan.");
            var groups = ((IEnumerable<CleanupGroup>)groupsGrid.ItemsSource).ToList();
            if (groups.Any(g => g.Selected != (!developerMode && (g.Id == "user-temp" || g.Id == "windows-temp"))))
                throw new InvalidOperationException("Optional error reports or shader caches must not be selected by default.");
            if (selectAllGroupsBox == null || !selectAllGroupsBox.IsVisible || headerSelectAllBox == null || !headerSelectAllBox.IsVisible)
                throw new InvalidOperationException("Select-all checkboxes are missing or hidden.");
            var selectableBefore = SelectableGroups();
            var originalSelections = groups.ToDictionary(g => g.Id, g => g.Selected, StringComparer.OrdinalIgnoreCase);
            string originalStatus = statusText.Text;
            if (selectableBefore.Count > 0)
            {
                ToggleSelectAllGroups();
                if (!selectableBefore.All(g => g.Selected) || selectAllGroupsBox.IsChecked != true || headerSelectAllBox.IsChecked != true)
                    throw new InvalidOperationException("Select-all did not check every cleanable group.");
                ToggleSelectAllGroups();
                if (selectableBefore.Any(g => g.Selected) || selectAllGroupsBox.IsChecked != false || headerSelectAllBox.IsChecked != false)
                    throw new InvalidOperationException("Select-all did not clear cleanable groups.");
                foreach (var g in groups) g.Selected = originalSelections[g.Id];
                groupsGrid.Items.Refresh();
                groupsGrid.UpdateLayout();
                Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
                UpdateSelection();
                statusText.Text = originalStatus;
            }
            else if (selectAllGroupsBox.IsEnabled || headerSelectAllBox.IsEnabled)
                throw new InvalidOperationException("Select-all must be disabled when no cleanable group exists.");
            if (groups.Count == 0) return;
            var row = groupsGrid.ItemContainerGenerator.ContainerFromIndex(0) as DataGridRow;
            CheckBox checkbox = VisualChild<CheckBox>(row);
            if (checkbox == null) throw new InvalidOperationException("Group selection checkbox did not render.");
            bool original = groups[0].Selected;
            checkbox.IsChecked = !original;
            Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            if (groups[0].Selected == original) throw new InvalidOperationException("Group selection binding failed.");
            checkbox.IsChecked = original;
            Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            var folderColumn = Find<DataGridTemplateColumn>("FolderScanColumn");
            if (folderColumn.Visibility != (developerMode ? Visibility.Visible : Visibility.Collapsed))
                throw new InvalidOperationException("Folder scan column visibility is incorrect.");
            if (developerMode)
            {
                Button folderButton = RowButton(row, "scan-group");
                if (folderButton == null || !Object.Equals(folderButton.Tag, "scan-group") || !Object.ReferenceEquals(folderButton.DataContext, groups[0]) || !folderButton.IsEnabled)
                    throw new InvalidOperationException("Folder scan button did not render or bind to its row.");
                Button runButton = RowButton(row, "run-group");
                if (runButton == null || !Object.ReferenceEquals(runButton.DataContext, groups[0]) || runButton.IsEnabled != groups[0].CanRunRowAction)
                    throw new InvalidOperationException("Command/action button did not bind to its row.");
            }
        }

        public void VerifyWorkspacePage(string directory)
        {
            EnterWorkspaceMode();
            Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            if (!workspaceMode || Find<Grid>("WorkspacePage").Visibility != Visibility.Visible || workspaceCleanButton.IsEnabled)
                throw new InvalidOperationException("Workspace page did not initialize safely.");
            if (((ComboBoxItem)workspaceIdleBox.SelectedItem).Tag.ToString() != "30")
                throw new InvalidOperationException("Workspace default idle filter should be 30 days.");
            var content = (FrameworkElement)Window.Content;
            content.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            SavePng(bitmap, Path.Combine(directory, "preview-workspace.png"));
            SetMode(true);
        }

        public void VerifyPreviewAndLogs(string directory)
        {
            SetMode(false);
            var fakeGroup = new CleanupGroup("user-temp", "File tạm mẫu", "", @"C:\Users\Public\Temp");
            fakeGroup.Files.Add(new FileCandidate { Path = @"C:\Users\Public\Temp\a.log", Root = fakeGroup.Root, GroupName = fakeGroup.Name, Length = 2048, LastWriteUtc = DateTime.UtcNow });
            fakeGroup.Files.Add(new FileCandidate { Path = @"C:\Users\Public\Temp\b.dmp", Root = fakeGroup.Root, GroupName = fakeGroup.Name, Length = 4096, LastWriteUtc = DateTime.UtcNow });
            scan = new ScanResult { Groups = new List<CleanupGroup> { fakeGroup }, CutoffUtc = DateTime.MaxValue };
            UpdateSelection();
            if (!previewButton.IsEnabled || SelectedFiles().Count != 2)
                throw new InvalidOperationException("Preview candidates were not prepared.");
            var previewDialog = BuildPreviewWindow();
            try
            {
                previewDialog.ShowActivated = false; previewDialog.ShowInTaskbar = false; previewDialog.Opacity = 0; previewDialog.Show();
                previewDialog.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
                var filterBox = VisualChild<TextBox>(previewDialog);
                if (filterBox == null) throw new InvalidOperationException("Preview filter box missing.");
                filterBox.Text = ".dmp";
                previewDialog.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
                fakeGroup.Files[1].Included = false;
                UpdateSelection();
                if (SelectedFiles().Count != 1 || fakeGroup.Count != 1)
                    throw new InvalidOperationException("Excluding a file in preview did not update SelectedFiles/Group.Count.");
            }
            finally { previewDialog.Close(); scan = null; ResetGroups(); UpdateSelection(); }

            string smokeLogDir = Path.Combine(directory, "smoke-logs");
            if (Directory.Exists(smokeLogDir)) Directory.Delete(smokeLogDir, true);
            Directory.CreateDirectory(smokeLogDir);
            File.WriteAllText(Path.Combine(smokeLogDir, "cleanup-20261204-120000-12345678.tsv"),
                "time_utc\taction\tbytes\tpath\tdetail\n2026-12-04T12:00:00.0000000Z\tEND\t4096\t\tdeleted=2; deleted_dirs=1; skipped=0; canceled=False\n", Encoding.UTF8);
            var logDialog = BuildLogHistoryWindow(smokeLogDir);
            try
            {
                logDialog.ShowActivated = false; logDialog.ShowInTaskbar = false; logDialog.Opacity = 0; logDialog.Show();
                logDialog.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
                var grid = VisualChild<DataGrid>(logDialog);
                if (grid == null || grid.Items.Count != 1) throw new InvalidOperationException("Log history dialog did not load log summary.");
            }
            finally { logDialog.Close(); }
        }

        private sealed class FakeOtherRecycleBackend : IOtherRecycleBackend
        {
            public string LastPath;
            public OtherRecycleOutcome MoveToRecycleBin(string targetPath, IntPtr owner)
            {
                LastPath = targetPath;
                return new OtherRecycleOutcome { Moved = true };
            }
        }

        public void VerifyDynamicOtherAndDrillDown(string directory)
        {
            SetMode(true);
            if (selectAllGroupsBox.Visibility != Visibility.Visible)
                throw new InvalidOperationException("SelectAllGroupsBox initial visibility is invalid.");
            if (recycleGroupButton.Visibility != Visibility.Visible || recycleGroupButton.IsEnabled)
                throw new InvalidOperationException("RecycleGroupButton initial state is invalid.");

            string fakeRoot = Path.Combine(directory, "smoke-other-app");
            Directory.CreateDirectory(Path.Combine(fakeRoot, "Cache"));
            File.WriteAllText(Path.Combine(fakeRoot, @"Cache\item.bin"), "cached");
            var safeGroup = new CleanupGroup("dyn-smoke", "Smoke App", "", fakeRoot, true, CleanupRule.SafeSubcaches);
            safeGroup.Measured = true; safeGroup.Present = true;
            safeGroup.Files.Add(new FileCandidate { Path = Path.Combine(fakeRoot, @"Cache\item.bin"), Root = fakeRoot, GroupName = safeGroup.Name, Length = 6 });
            var secondSafeGroup = new CleanupGroup("dyn-smoke-2", "Smoke App 2", "", fakeRoot + "-2", true, CleanupRule.SafeSubcaches);
            secondSafeGroup.Measured = true; secondSafeGroup.Present = true;
            secondSafeGroup.Files.Add(new FileCandidate { Path = Path.Combine(fakeRoot + "-2", @"Cache\item.bin"), Root = fakeRoot + "-2", GroupName = secondSafeGroup.Name, Length = 6 });
            scan = new ScanResult { Groups = new List<CleanupGroup> { safeGroup, secondSafeGroup }, CutoffUtc = DateTime.MaxValue };
            groupsGrid.ItemsSource = scan.Groups;
            groupsGrid.SelectedItem = safeGroup;
            UpdateSelection();
            if (!selectAllGroupsBox.IsEnabled || !headerSelectAllBox.IsEnabled || !recycleGroupButton.IsEnabled)
                throw new InvalidOperationException("Dynamic Other controls did not enable for valid scanned group.");
            safeGroup.Selected = true;
            UpdateSelection();
            if (selectAllGroupsBox.IsChecked != null || headerSelectAllBox.IsChecked != null)
                throw new InvalidOperationException("Partial selection did not set indeterminate state.");
            ToggleSelectAllGroups();
            if (!safeGroup.Selected || !secondSafeGroup.Selected || !cleanButton.IsEnabled || selectAllGroupsBox.IsChecked != true || headerSelectAllBox.IsChecked != true)
                throw new InvalidOperationException("ToggleSelectAllGroups did not select all safe groups.");
            ToggleSelectAllGroups();
            if (safeGroup.Selected || secondSafeGroup.Selected || cleanButton.IsEnabled || selectAllGroupsBox.IsChecked != false || headerSelectAllBox.IsChecked != false)
                throw new InvalidOperationException("ToggleSelectAllGroups did not deselect all safe groups.");

            var fakeBackend = new FakeOtherRecycleBackend();
            var recycleCtrl = new MainController(otherRecycle: new OtherRecycleService(fakeBackend));
            recycleCtrl.Window.Owner = Window; recycleCtrl.Window.ShowActivated = false; recycleCtrl.Window.ShowInTaskbar = false; recycleCtrl.Window.Opacity = 0;
            recycleCtrl.confirmationProbe = (t, m) => true;
            var previousContext = SynchronizationContext.Current;
            try
            {
                recycleCtrl.Window.Show();
                recycleCtrl.SetMode(true);
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(recycleCtrl.Window.Dispatcher));
                var task = recycleCtrl.MoveTargetToRecycleAsync(fakeRoot, safeGroup, 6, safeGroup.Name, Path.Combine(directory, "smoke-recycle-logs"));
                var frame = new DispatcherFrame();
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                var deadline = Stopwatch.StartNew();
                timer.Tick += delegate { if (task.IsCompleted || deadline.Elapsed > TimeSpan.FromSeconds(5)) frame.Continue = false; };
                timer.Start();
                try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
                if (!task.IsCompleted) throw new InvalidOperationException("OtherRecycleService smoke flow timed out.");
                bool moved = task.GetAwaiter().GetResult();
                if (!moved || fakeBackend.LastPath != PathPolicy.Normalize(fakeRoot))
                    throw new InvalidOperationException("OtherRecycleService smoke integration failed.");
            }
            finally { SynchronizationContext.SetSynchronizationContext(previousContext); recycleCtrl.Window.Close(); }

            scan = null; ResetGroups(); UpdateSelection();
        }

        private static Button RowButton(DependencyObject parent, string tag)
        {
            if (parent == null) return null;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                var button = child as Button;
                if (button != null && Object.Equals(button.Tag, tag)) return button;
                var match = RowButton(child, tag); if (match != null) return match;
            }
            return null;
        }

        private static T VisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                T match = child as T ?? VisualChild<T>(child);
                if (match != null) return match;
            }
            return null;
        }

        public void VerifyCommandDialogs()
        {
            SetMode(true);
            var sampleRunner = new CommandRunner(new[] {
                OtherRecipeCatalog.BuildById("gradle-caches", @"C:\Users\Smoke\.gradle\caches", "smoke"),
                OtherRecipeCatalog.BuildById("codex-data", @"C:\Users\Smoke\.codex", "smoke"),
                OtherRecipeCatalog.CreateWindowsUpdateGroup(WindowsUpdateCache.Root)
            }, true, name => null, () => false, () => false, () => true, () => false);
            ConfirmCommand(sampleRunner.Prepare("gradle-caches"), true);
            ConfirmCommand(sampleRunner.Prepare("codex-data"), true, true);
            var updatePlan = sampleRunner.Prepare(WindowsUpdateCache.GroupId);
            if (!updatePlan.Description.Contains(WindowsUpdateCache.Warning)) throw new InvalidOperationException("Windows Update confirmation is missing its warning.");
            ConfirmCommand(updatePlan, true);
            cancellation = new CancellationTokenSource(); SetBusy(true);
            if (!cancelButton.IsEnabled || cancelButton.Visibility != Visibility.Visible) throw new InvalidOperationException("Preflight cancellation is unavailable.");
            RequestCancel();
            if (!cancellation.IsCancellationRequested) throw new InvalidOperationException("Preflight cancellation did not reach the validator.");
            cancellation.Dispose(); cancellation = null;
            SetBusy(true, false);
            if (cancelButton.Visibility != Visibility.Collapsed || cancelButton.IsEnabled || groupsGrid.IsEnabled)
                throw new InvalidOperationException("Windows Update operation must wait for service recovery without cancellation.");
            RequestCancel();
            Window.Close();
            if (!Window.IsVisible || !statusText.Text.Contains("khởi động lại dịch vụ"))
                throw new InvalidOperationException("Window closed before service recovery finished.");
            SetBusy(false);
            ConfirmAction("Xác nhận dọn file tạm", "Xóa vĩnh viễn các file tạm đã chọn?\n\nDữ liệu mẫu kiểm thử; không thực hiện xóa.", null, "preview-confirm-temp.png");
            ConfirmAction("Xác nhận dọn Thùng rác · Tất cả ổ đĩa", "Xóa vĩnh viễn toàn bộ mục trong Thùng rác trên tất cả ổ đĩa?\n\nDữ liệu mẫu kiểm thử; không gọi API xóa.", null, "preview-confirm-recycle.png");
        }

        public void VerifyAdminAccess()
        {
            bool elevated = false; int warnings = 0;
            var controller = new MainController(() => elevated, message => {
                if (message != WindowsUpdateCache.AccessWarning) throw new InvalidOperationException("Missing administrator warning.");
                warnings++;
            });
            controller.Window.Owner = Window; controller.Window.ShowActivated = false;
            controller.Window.ShowInTaskbar = false; controller.Window.Opacity = 0;
            controller.Window.Show(); controller.SetMode(true);
            controller.Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            var groups = ((IEnumerable<CleanupGroup>)controller.groupsGrid.ItemsSource).ToList();
            var locked = groups.Single(g => g.Id == WindowsUpdateCache.GroupId);
            if (!locked.State.Contains("không được truy cập")) throw new InvalidOperationException("Locked row has no administrator notice.");
            var row = (DataGridRow)controller.groupsGrid.ItemContainerGenerator.ContainerFromItem(locked);
            if (row == null) throw new InvalidOperationException("Windows Update row did not render.");
            var click = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, System.Windows.Input.MouseButton.Left) {
                RoutedEvent = UIElement.PreviewMouseDownEvent, Source = row
            };
            row.RaiseEvent(click);
            if (!click.Handled || warnings != 1 || controller.groupsGrid.SelectedItem != null)
                throw new InvalidOperationException("Non-admin mouse access was not blocked immediately.");
            controller.groupsGrid.SelectedItem = locked;
            if (warnings != 2 || controller.groupsGrid.SelectedItem != null)
                throw new InvalidOperationException("Non-admin keyboard/selection access was not blocked.");
            controller.ScanAsync(locked.Id).GetAwaiter().GetResult();
            controller.RunCommandAsync(locked.Id).GetAwaiter().GetResult();
            if (warnings != 4 || controller.busy || controller.scan != null || locked.Measured)
                throw new InvalidOperationException("Non-admin action reached scanning or command confirmation.");
            elevated = true; controller.groupsGrid.SelectedItem = locked;
            if (controller.groupsGrid.SelectedItem != locked || !controller.RequireGroupAccess(locked.Id) || warnings != 4)
                throw new InvalidOperationException("Administrator could not access Windows Update.");
            elevated = false; controller.ShowGuide();
            var otherGroup = groups.FirstOrDefault(g => g.Id != WindowsUpdateCache.GroupId);
            if (warnings != 5 || (otherGroup != null && !controller.RequireGroupAccess(otherGroup.Id)) || warnings != 5)
                throw new InvalidOperationException("Guide access bypassed the administrator check or other groups were blocked.");
            if (otherGroup != null)
            {
                controller.groupsGrid.SelectedItem = otherGroup;
                if (controller.groupsGrid.SelectedItem == null || warnings != 5) throw new InvalidOperationException("Other groups are incorrectly restricted.");
            }
            controller.Window.Close();
        }

        public void VerifyTempElevation()
        {
            foreach (string scenario in new[] { "no", "uac-no", "failed", "yes", "admin", "busy", "other" })
            {
                int launches = 0, prompts = 0; bool elevated = scenario == "admin";
                var controller = new MainController(() => elevated, elevatedLauncher: info => {
                    launches++;
                    if (!info.UseShellExecute || info.Verb != "runas" || info.FileName != Assembly.GetExecutingAssembly().Location || info.Arguments != "--windows-temp-admin 7" || info.RedirectStandardInput)
                        throw new InvalidOperationException("Elevation is not scoped to relaunching this EXE with the age option.");
                    if (scenario == "uac-no") throw new System.ComponentModel.Win32Exception(1223);
                    return scenario != "failed";
                });
                controller.Window.Owner = Window; controller.Window.ShowActivated = false; controller.Window.ShowInTaskbar = false; controller.Window.Opacity = 0;
                controller.confirmationProbe = (title, message) => {
                    prompts++;
                    if (!message.Contains("Chưa xóa file") || !message.Contains("Chọn Không") || !message.Contains("UAC")) throw new InvalidOperationException("Missing elevation consent explanation.");
                    return controller.ConfirmAction(title, message, null, "preview-temp-elevation-" + scenario + ".png", scenario != "no");
                };
                try {
                    controller.Window.Show(); controller.ConfigureWindowsTemp(7);
                    if (controller.scan != null || ((IEnumerable<CleanupGroup>)controller.groupsGrid.ItemsSource).Any(group => group.Selected != (group.Id == "windows-temp")))
                        throw new InvalidOperationException("Elevation startup reused candidates or selected other users' temp data.");
                    if (controller.Find<StackPanel>("TempAdminNotice").Visibility != (elevated ? Visibility.Collapsed : Visibility.Visible))
                        throw new InvalidOperationException("Temp administrator notice does not reflect current rights.");
                    if (scenario == "busy") controller.SetBusy(true);
                    if (scenario == "other") controller.SetMode(true);
                    bool opened = controller.RequestTempElevation();
                    bool blocked = scenario == "admin" || scenario == "busy" || scenario == "other";
                    if (opened != (scenario == "yes") || prompts != (blocked ? 0 : 1) || launches != (blocked || scenario == "no" ? 0 : 1) ||
                        controller.Window.IsVisible != (scenario != "yes") || controller.scan != null)
                        throw new InvalidOperationException("Elevation consent/cancel/relaunch flow failed: " + scenario);
                    if (scenario == "uac-no" && !controller.statusText.Text.Contains("chưa cấp quyền")) throw new InvalidOperationException("UAC refusal was not handled.");
                    if (scenario == "busy") controller.SetBusy(false);
                } finally { controller.Window.Close(); }
            }
            foreach (int expected in new[] { 0, 1, 7, 14, 30 }) {
                int parsed;
                if (!TempElevation.TryReadArguments(new[] { "--windows-temp-admin", expected.ToString() }, out parsed) || parsed != expected)
                    throw new InvalidOperationException("Elevation startup lost retention setting.");
            }
            foreach (string[] invalid in new[] {
                new[] { "--windows-temp-admin" }, new[] { "--windows-temp-admin", "-1" }, new[] { "--windows-temp-admin", "365" },
                new[] { "--windows-temp-admin", "0", "delete" }, new[] { "--windows-temp-admin", "C:\\Windows" }
            }) {
                bool rejected = false; try { int parsed; TempElevation.TryReadArguments(invalid, out parsed); } catch (ArgumentException) { rejected = true; }
                if (!rejected) throw new InvalidOperationException("Elevation accepted unexpected startup arguments.");
            }
        }

        public void VerifyRecyclePage()
        {
            EnterRecycleMode(); recycleInfo = null; UpdateRecycleInfo();
            if (recycleEmptyButton.IsEnabled) throw new InvalidOperationException("Empty recycle bin enabled before reading its size.");
            recycleInfo = new RecycleBinInfo(0, 0); UpdateRecycleInfo();
            if (recycleEmptyButton.IsEnabled) throw new InvalidOperationException("Empty recycle bin enabled for an empty bin.");
            recycleInfo = new RecycleBinInfo(512L * 1024 * 1024, 27); UpdateRecycleInfo();
            if (!recycleEmptyButton.IsEnabled) throw new InvalidOperationException("Recycle cleanup disabled for a non-empty bin.");
            SetBusy(true, false);
            if (recycleEmptyButton.IsEnabled || recycleRefreshButton.IsEnabled || recycleNavButton.IsEnabled || cancelButton.Visibility == Visibility.Visible)
                throw new InvalidOperationException("Recycle operation did not disable controls or incorrectly offered cancellation.");
            SetBusy(false);
            ShowRecycleResult(new RecycleBinResult { Attempted = true, Finished = true, Deleted = 2, Skipped = 1, After = new RecycleBinInfo(1024, 1) });
            if (busy || Find<ProgressBar>("RecycleProgress").Visibility != Visibility.Collapsed || !recycleEmptyButton.IsEnabled ||
                !Find<TextBlock>("RecycleStatusText").Text.Contains("Đã xóa 2 mục; bỏ qua 1 mục."))
                throw new InvalidOperationException("Skipped recycle items left the UI busy or hid the partial result.");
            Find<TextBlock>("RecycleStatusText").Text = "Dữ liệu mẫu kiểm thử giao diện; chưa đọc hoặc dọn Thùng rác thật.";
            Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
            var content = (FrameworkElement)Window.Content; content.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            SavePng(bitmap, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "preview-recycle-bin.png"));
            VerifyRecyclePermissionFlow(false);
            VerifyRecyclePermissionFlow(true);
        }

        private sealed class RecycleSmokeBackend : IRecycleBinBackend
        {
            public int Deleted, Attempts;
            public RecycleBinInfo Query(string root) { return new RecycleBinInfo((2 - Deleted) * 1024, 2 - Deleted); }
            public IList<RecycleBinItem> Snapshot() { return new[] { new RecycleBinItem("Thư mục mẫu cần quyền xóa"), new RecycleBinItem("File mẫu tiếp theo") }; }
            public RecycleDeleteOutcome Delete(RecycleBinItem item, bool elevation, IntPtr owner) {
                Attempts++;
                if (item.Name.StartsWith("Thư mục") && !elevation) return new RecycleDeleteOutcome(false, true, "Fixture needs permission.");
                Deleted++; return new RecycleDeleteOutcome(true, false, "Fixture only; no real deletion.");
            }
        }

        private void VerifyRecyclePermissionFlow(bool allow)
        {
            var backend = new RecycleSmokeBackend();
            var controller = new MainController(recycleOperations: new RecycleBinService(backend));
            controller.Window.Owner = Window; controller.Window.ShowActivated = false; controller.Window.ShowInTaskbar = false; controller.Window.Opacity = 0;
            int prompts = 0;
            controller.confirmationProbe = (title, message) => {
                bool permission = title.StartsWith("Cho phép"); if (permission) prompts++;
                return controller.ConfirmAction(title, message, null,
                    permission ? (allow ? "preview-recycle-permission-yes.png" : "preview-recycle-permission-no.png") : "preview-recycle-start.png", !permission || allow);
            };
            var previousContext = SynchronizationContext.Current;
            try {
                controller.Window.Show(); controller.EnterRecycleMode(); controller.recycleInfo = backend.Query(null); controller.UpdateRecycleInfo();
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(controller.Window.Dispatcher));
                var task = controller.EmptyRecycleAsync();
                var frame = new DispatcherFrame(); var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                var deadline = Stopwatch.StartNew();
                timer.Tick += delegate { if (task.IsCompleted || deadline.Elapsed > TimeSpan.FromSeconds(5)) frame.Continue = false; };
                timer.Start(); try { Dispatcher.PushFrame(frame); } finally { timer.Stop(); }
                if (!task.IsCompleted) throw new InvalidOperationException("Recycle Yes/No flow did not finish without Stop.");
                task.GetAwaiter().GetResult();
                controller.Window.Dispatcher.Invoke(DispatcherPriority.ContextIdle, new Action(delegate { }));
                string expected = allow ? "Đã xóa 2 mục; bỏ qua 0 mục." : "Đã xóa 1 mục; bỏ qua 1 mục.";
                if (prompts != 1 || backend.Attempts != (allow ? 3 : 2) || controller.busy ||
                    controller.Find<ProgressBar>("RecycleProgress").Visibility != Visibility.Collapsed ||
                    !controller.Find<TextBlock>("RecycleStatusText").Text.Contains(expected))
                    throw new InvalidOperationException("Recycle permission response hid the result or left the UI busy.");
            } finally { SynchronizationContext.SetSynchronizationContext(previousContext); controller.Window.Close(); }
        }
    }
}
