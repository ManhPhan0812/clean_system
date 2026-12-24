# Dọn dẹp ổ cứng

**v1.2.0** · **by Until You**

Ứng dụng desktop tiếng Việt để quét và dọn **file tạm trên ổ C**, thống kê & dọn **Other / dữ liệu lập trình**, thu hồi dung lượng **Dự án cũ trên mọi ổ đĩa**, và dọn **Thùng rác**, viết bằng C# / WPF. Chạy tại máy, không gửi dữ liệu lên mạng, không cần cài Node.js, Python hoặc .NET SDK.

## Chạy ứng dụng

Yêu cầu Windows 10/11 và .NET Framework 4.8. Tải `DonDepOCung.exe` tại [GitHub Releases](https://github.com/ManhPhan0812/clean_system/releases/latest) và mở trực tiếp, hoặc mở `dist\DonDepOCung.exe` sau khi build.

Nút **Làm mới** cạnh **Dung lượng trống · C:** có trên cả **Dọn file tạm** và **Other / lập trình** để cập nhật dung lượng trống, đã dùng và thanh dung lượng ổ C. Thao tác này giữ kết quả quét và các mục đã chọn; không quét lại thư mục. Có thể bấm vào tiêu đề cột **TỔNG** hoặc **CÓ THỂ DỌN** để sắp xếp các nhóm theo dung lượng.

1. Mặc định **Không giới hạn ngày**: xét cả file mới tạo trong Temp người dùng và Temp Windows. Có thể chọn 1, 7, 14 hoặc 30 ngày để giữ lại file mới hơn ngưỡng.
2. Tùy chọn **Xóa thư mục rỗng** (mặc định tắt) sẽ dọn thêm các thư mục con hoàn toàn rỗng bên trong các nhóm file tạm đã chọn sau khi xóa file (không xóa thư mục gốc).
3. Bấm **Quét ổ C**. Quét chỉ đọc thông tin qua Win32 `FindFirstFileExW`, chưa xóa dữ liệu.
4. Bấm ô **Chọn tất cả** trên thanh công cụ hoặc ngay ở tiêu đề cột checkbox để chọn/bỏ chọn nhanh tất cả các nhóm có thể dọn (trước hoặc sau khi quét; lựa chọn trước khi quét vẫn được giữ nguyên sau khi quét xong), hoặc tích từng dòng; bấm **Xem danh sách** để tìm kiếm/lọc theo tên hoặc đuôi file (`.log`, `.dmp`, `.tmp`…), sắp xếp theo kích thước/thời gian, mở vị trí file trong Explorer, hoặc **bỏ chọn từng file cụ thể** cần giữ lại.
5. Bấm **Dọn mục đã chọn** và đọc xác nhận. File được xóa **vĩnh viễn**, không qua Thùng rác.
6. Quét lại sau khi dọn để cập nhật. Có thể bấm **Dừng**; những file đã xóa trước khi dừng không được khôi phục.

Ứng dụng khởi động tức thì bằng quyền tài khoản hiện tại (bước dò tìm CLI lập trình chạy ngầm song song sau khi giao diện hiển thị). Khi quét có chọn **File tạm Windows**, log CBS hoặc memory dump mà chưa có quyền quản trị, ứng dụng hỏi **Có / Không**: chọn **Có** để Windows hiện UAC và mở lại chính EXE bằng quyền quản trị; chọn **Không** hoặc từ chối UAC để tiếp tục bằng quyền hiện tại, bỏ qua mục thiếu quyền. Có thể bấm **Cấp quyền quản trị** để thử lại. Bản quản trị giữ lựa chọn tuổi file, tích nhóm Windows Temp cùng các mục rác hệ thống đã tích trước đó và yêu cầu quét lại rồi xác nhận dọn; không chuyển danh sách file từ bản cũ và không tự xóa sau UAC.

## Phạm vi và cách kiểm tra (Dọn file tạm)

Chỉ quét các đường dẫn sau nếu nằm trên ổ C:

- `%LOCALAPPDATA%\Temp` và `%WINDIR%\Temp` (chọn sẵn sau khi quét).
- `%LOCALAPPDATA%\Microsoft\Windows\WER\ReportArchive` và `ReportQueue` (tùy chọn).
- `%PROGRAMDATA%\Microsoft\Windows\WER\ReportArchive` và `ReportQueue` (tùy chọn).
- `%LOCALAPPDATA%\D3DSCache`, `%LOCALAPPDATA%\NVIDIA\DXCache`, `%LOCALAPPDATA%\NVIDIA\GLCache`, `%LOCALAPPDATA%\AMD\DxCache` (cache shader đồ họa · tùy chọn, tự bỏ qua file đang mở).
- `%LOCALAPPDATA%\CrashDumps` (file `.dmp` lỗi ứng dụng · tùy chọn).
- Rác hệ thống (tùy chọn, chỉ xóa đúng tên file, không đi vào thư mục con trừ `LiveKernelReports`):
  - `%LOCALAPPDATA%\Microsoft\Windows\Explorer`: `thumbcache_*.db`, `iconcache_*.db` (file Explorer đang mở được bỏ qua).
  - `%WINDIR%\Logs\CBS`: `CbsPersist_*.log`/`.cab` · `%WINDIR%\Minidump` và `%WINDIR%\LiveKernelReports`: `*.dmp` · `%WINDIR%\MEMORY.DMP`. Các mục này cần quyền quản trị (trừ cache ảnh thu nhỏ). Dump dùng để tìm nguyên nhân màn hình xanh nên **Chọn tất cả** không tích chúng; muốn xóa phải tích từng dòng.

Nút **Dọn sâu Windows** trên thanh bên mở PowerShell quản trị (sau xác nhận và UAC) để chạy `Delete-DeliveryOptimizationCache -Force` và `DISM /Online /Cleanup-Image /StartComponentCleanup` (không dùng `/ResetBase`). Kết quả hiện trong cửa sổ đó, không ghi vào nhật ký ứng dụng.

Báo cáo lỗi, cache shader và crash dumps là nhóm tùy chọn, không chọn sẵn. Xóa nhóm `ReportQueue` có thể làm mất báo cáo lỗi chưa gửi.

Ở chế độ **Không giới hạn ngày**, không loại file vì ngày tạo hoặc ngày sửa. Nếu chọn mức 1/7/14/30 ngày, chỉ nhận file có cả ngày tạo và ngày sửa cuối cùng cũ hơn ngưỡng; dòng **Giữ do tuổi file** cho biết số file và dung lượng bị loại vì điều kiện này. Trước khi xóa, kiểm tra lại đường dẫn thực tế, mã định danh file, dung lượng và thời gian. Bỏ qua file đang được đọc/ghi, file chỉ đọc, file hệ thống, file offline, hard link, symlink/junction và thư mục có tổ tiên là liên kết. Không đổi quyền hoặc thuộc tính để ép xóa. Khi bật **Xóa thư mục rỗng**, ứng dụng gọi `RemoveDirectoryW` từ dưới lên (chỉ thành công khi thư mục hoàn toàn trống, không phải `ReparsePoint` và không bao giờ xóa thư mục gốc).

Chức năng dọn file tạm không quét/xóa Downloads, Desktop, Documents, Thùng rác, bộ nhớ trình duyệt, Registry, `Windows.old`, `WinSxS`, `SoftwareDistribution`, `pagefile.sys` hoặc `hiberfil.sys`. **Thùng rác** và **Dự án cũ** có màn hình riêng và yêu cầu xác nhận riêng. **Windows Update · Download** trong Other có thao tác riêng để dọn cache cập nhật. Nút **Lưu trữ Windows** mở công cụ của Windows để người dùng tự xem thêm các mục.

Mỗi nhóm có thể dọn giới hạn `100.000` ứng viên file trong bộ nhớ; các nhóm chỉ thống kê (`InspectOnly`) trong Other đo tới `2.000.000` mục để phản ánh sát dung lượng thực của các kho gói lớn. Dấu `≥` biểu thị kết quả một phần. Lần quét bị dừng không thể dùng để dọn.

## Nhật ký & Lịch sử dọn dẹp

Tất cả nhật ký lưu ở `%LOCALAPPDATA%\CleanSystem\Logs` với cờ `WriteThrough` (không xóa dữ liệu nếu chưa tạo/ghi được nhật ký). Bấm **Nhật ký dọn dẹp** trên thanh bên để mở trình xem lịch sử ngay trong ứng dụng:

- Tổng hợp tổng số phiên chạy, tổng số mục đã xóa và tổng dung lượng giải phóng từ cả 4 loại log (`cleanup-*.tsv`, `command-*.log`, `recycle-bin-*.log`, `workspace-*.log`). Thao tác đưa vào Thùng rác (`recycle-move-*.log`) được liệt kê nhưng không tính là đã xóa hay giải phóng.
- Chọn từng dòng để đọc nội dung chi tiết ngay bên dưới, bấm **Mở thư mục Logs ↗** để mở trong File Explorer, hoặc **Xóa nhật ký > 90 ngày** để dọn các tệp nhật ký cũ do ứng dụng tạo ra.

## Dự án cũ (Workspace Cleaner)

Mở **Dự án cũ** trên sidebar để tìm các thư mục build và dependency sinh lại được trong một thư mục chứa mã nguồn (hỗ trợ cả ổ `C:`, `D:` và các ổ đĩa nội bộ khác):

1. Nhập đường dẫn hoặc bấm **Chọn thư mục…** (ví dụ `D:\Source` hoặc `C:\Projects`). Ứng dụng từ chối quét gốc ổ đĩa (`C:\`, `D:\`), thư mục hệ thống Windows/Program Files/AppData, thư mục gốc `%USERPROFILE%` và các đường dẫn liên kết.
2. Chọn bộ lọc **Độ cũ dự án** (mặc định **Không sửa ≥ 30 ngày**, tính theo thời điểm sửa đổi gần nhất của các tệp mã nguồn trong dự án).
3. Chỉ nhận diện thư mục khi thư mục cha có đúng tệp cấu hình dự án tương ứng:
   - `package.json` → `node_modules`, `.next`, `.nuxt`, `.svelte-kit`, `.turbo`, `.angular`
   - `Cargo.toml` hoặc `pom.xml` → `target`
   - `*.csproj`, `*.fsproj`, `*.vbproj` → `bin`, `obj`
   - `pubspec.yaml` → `build`, `.dart_tool`
   - `build.gradle`, `build.gradle.kts`, `settings.gradle*` → `build`, `.gradle`
   - `pyproject.toml`, `requirements.txt`, `setup.py`, `*.py` → `__pycache__`, `.pytest_cache`, `.mypy_cache`, `.ruff_cache`, và `.venv`/`venv` (môi trường ảo Python luôn là tùy chọn, **không tự động chọn sẵn**).
4. Khi dọn `node_modules` (ví dụ dự án dùng `pnpm` hoặc monorepo), các junction/symlink nằm bên trong chỉ bị gỡ liên kết (`RemoveDirectoryW`/`DeleteFileW` trên chính điểm liên kết) mà **không bao giờ đệ quy sang thư mục đích bên ngoài**. Trước khi xóa, ứng dụng kiểm tra lại tệp cấu hình dự án vẫn còn tồn tại và ghi nhật ký `workspace-*.log`.

## Extension bản cũ (VS Code / Cursor)

Mở **Extension cũ** trên sidebar để liệt kê các thư mục phiên bản cũ trong `%USERPROFILE%\.vscode\extensions` và `%USERPROFILE%\.cursor\extensions`. Một thư mục chỉ được liệt kê khi không `extensions.json` nào (mặc định hoặc của từng profile) đang dùng nó, và thuộc một trong hai loại:

- cùng extension đó có phiên bản **mới hơn** đang được dùng và còn trên đĩa, hoặc
- thư mục ẩn dạng `.<GUID>` mà trình soạn thảo xóa hoặc cài dở (hiện là **Thư mục ẩn còn sót**).

Extension đang dùng, cài đặt và extension không có bản thay thế được giữ nguyên. Nếu một danh sách không đọc được, ứng dụng bỏ qua toàn bộ trình soạn thảo đó. Bỏ tích mục muốn giữ, đóng VS Code/Cursor rồi bấm **Đưa mục đã chọn vào Thùng rác**; dung lượng chỉ được giải phóng sau khi dọn Thùng rác. Nhật ký lưu tại `recycle-move-*.log`. Không hỗ trợ bản portable, Insiders hoặc thư mục extension tùy chỉnh.

## Thùng rác

Mở **Thùng rác** trên sidebar để đọc tổng dung lượng và số mục trên **tất cả ổ đĩa của tài khoản Windows hiện tại**, bao gồm cả ổ C, D và các ổ khác. **Làm mới** cập nhật số liệu. **Mở Thùng rác Windows** mở File Explorer để xem/khôi phục dữ liệu cần giữ trước khi dọn.

Bấm **Dọn thùng rác** và xác nhận **Có / Không** để xóa vĩnh viễn các mục trong Thùng rác trên **tất cả ổ đĩa** của tài khoản hiện tại; không áp dụng thời gian giữ file. Dùng [SHQueryRecycleBinW](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shqueryrecyclebinw) với gốc `null` và [IFileOperation](https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ifileoperation) trên từng mục của namespace Thùng rác trên luồng STA có vòng xử lý thông điệp. Khi cần quyền xóa một mục, popup **Có / Không** cho phép nâng quyền riêng mục đó hoặc bỏ qua và tiếp tục các mục còn lại.

## Other / trên máy (phát hiện động 100%)

Mở **Other / trên máy** rồi bấm **Quét Other** (hoặc **Quét thư mục này** trên từng dòng) để tự động quét thực tế các thư mục đang tồn tại trên ổ C của chính máy tính đang chạy (không hiển thị các công cụ không cài trên máy). Kết quả tự động xếp mục chiếm nhiều GB nhất lên đầu và khử trùng lặp đối với các thư mục lồng nhau.

### Cách ứng dụng phát hiện & phân loại động

1. **Dò từ hệ thống tệp trên ổ C**: Quét các thư mục thực tế trong `%USERPROFILE%`, `%LOCALAPPDATA%`, `AppData\LocalLow`, `%APPDATA%`, `%PROGRAMDATA%` và các thư mục cấp gốc `C:\*` (loại trừ `Windows`, `Program Files`, thư mục cá nhân `Desktop`/`Documents`/`Downloads` và thư mục nhạy cảm như `.ssh`, `.gnupg`, `.aws`…).
2. **Dò song song từ CLI & biến môi trường**: Hỏi `go`, `npm`, `pnpm`, `yarn`, `bun`, `pip`, `uv`, `poetry`, `composer`, `dotnet`, kèm các biến môi trường cache (`GRADLE_USER_HOME`, `CARGO_HOME`, `DENO_DIR`, `CONDA_PKGS_DIRS`, `ANDROID_HOME`, `HF_HOME`, `OLLAMA_MODELS`, `*CACHE*`, `*STORE_DIR*`…). Nếu biến trỏ ra ngoài ổ C, dòng vẫn hiển thị với cảnh báo bị chặn quét/dọn.
3. **Kết hợp 2 cơ chế dọn an toàn**:
   - **Dọn chuẩn hóa theo công thức & dọn từng phần cache (Hướng 1)**: Ánh xạ tự động sang hơn 40 bộ công thức đã nghiên cứu:
     - **Lệnh CLI chính thức** (ghim biến môi trường vào đúng đường dẫn hiển thị): `go clean`, `npm cache clean --force`, `pnpm store prune`, `yarn cache clean`, `bun pm cache rm`, `deno clean`, `pip cache purge`, `uv cache clean`, `conda clean --all --yes`, `composer clear-cache`, `dotnet nuget locals`, `flutter pub cache clean`, `fvm remove <version>`.
     - **Thư mục cache an toàn & dọn hàng loạt** (`Chọn tất cả` trước hoặc sau khi quét → `Dọn mục đã chọn →`, hoặc nút `Dọn cache` ngay trên dòng): Gradle (`caches` giữ `modules-2`, `daemon` logs, `wrapper\dists`, `configuration-cache`, `native`), Cargo (`registry\cache`, `registry\src`, `git`), Rustup (`downloads`, `tmp`), Poetry, Chocolatey, Scoop, `.dartServer`, `.android\cache`/`build-cache`, `SquirrelTemp` & các bộ cập nhật `*-updater`, `C:\AMD`, `C:\NVIDIA\DisplayDriver`, `Playwright`/`Cypress`/`Puppeteer`.
     - **Ứng dụng & trình duyệt bảo vệ dữ liệu cá nhân (`SafeSubcaches` / `BrowserSubcaches`)**: Tự động chỉ dọn các thư mục con `Cache`, `Code Cache`, `GPUCache`, `DawnCache`, `ShaderCache`, `CachedData`, `Media Cache Files` bên trong VS Code, Cursor, JetBrains, Spotify (`Data`/`Storage`), Adobe, CapCut/Bytedance, Teams, Chrome, Edge, Brave, Zalo… và **tuyệt đối giữ nguyên** `User`, `Cookies`, `Login Data`, `Local Storage`, `tdata`, `Projects`, `extensions`.
   - **Xem cây thư mục con & Đưa vào Thùng rác có thể khôi phục (Hướng 2)**: Bấm **Cách dọn / Chi tiết…** để đo dung lượng từng thư mục con bên trong mục Other đang chọn. Với các thư mục không thuộc diện bảo vệ hệ thống (`Package Cache`, `Programs`, `Docker\wsl`, `.rustup`, `Android\Sdk`, `C:\dev`…), có thể bấm **Vào Thùng rác** (hoặc **Đưa mục con vào Thùng rác**) sử dụng Windows Shell `IFileOperation` (`FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE`) kèm khóa kiểm tra cờ `TSF_DELETE_RECYCLE_IF_POSSIBLE` (`0x0080`) để tự động hủy nếu Windows định chuyển sang xóa vĩnh viễn. Nhật ký lưu tại `recycle-move-*.log`.

### Cache app Microsoft Store

- **Cache app Microsoft Store · Packages**: chỉ xóa `TempState`, `AC\INetCache`, `AC\Temp`, `LocalCache\Local\go-build` và các thư mục cache bên trong `LocalCache` của từng app. Giữ `LocalState`, cấu hình, phiên đăng nhập và virtualenv. Thư mục này không thể đưa vào Thùng rác.
- **uv · cache trong app …**: nếu một app Store (ví dụ Codex) có cache uv riêng, nút **Chạy lệnh** xóa trọn nội dung cache đó thay vì xóa lẻ từng file. Ứng dụng từ chối chạy khi app Store đó còn mở (với Codex là cả khi Codex/ChatGPT chạy ngoài app Store).

### Cache Windows Update

Mục **Windows Update · Download** luôn được bảo vệ quyền quản trị (`Run as administrator`): kiểm tra WUA `RebootRequired`/`IsBusy`, dừng `wuauserv`/`bits`, xóa nội dung `Download` (giữ `DataStore`), rồi khởi động lại cả hai dịch vụ trong `finally`.

## Build và kiểm thử

Trong PowerShell ở thư mục dự án:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\Build.ps1 -Test
```

Script dùng trình biên dịch .NET Framework có sẵn trong Windows (`csc.exe`). Đầu ra: `dist\DonDepOCung.exe`. XAML nhúng trong `.exe`, không cần mang theo thư mục `src`.

## Cấu trúc

- `src/Cleaner.cs`: chính sách đường dẫn, quét nhanh qua `FindFirstFileExW`, xóa bằng Windows file handle, dọn thư mục con rỗng, nhật ký TSV.
- `src/Discovery.cs`: truy vấn song song đường dẫn cache từ các CLI trên máy.
- `src/OtherCatalog.cs`: phát hiện động 100% thư mục Other theo máy, danh mục công thức dọn chuẩn hóa, bảo vệ cấu hình/profile (`SafeSubcaches`/`BrowserSubcaches`), phân tích thư mục con và chuyển an toàn vào Thùng rác (`IFileOperation` + cờ `TSF_DELETE_RECYCLE_IF_POSSIBLE`).
- `src/Commands.cs`: tạo lệnh cố định, ghim biến môi trường, kiểm tra đích/tiến trình đang chạy, chạy CLI/PowerShell qua Windows Job Object.
- `src/WorkspaceCleaner.cs`: quét và dọn thư mục build dự án cũ theo tệp cấu hình dự án trên mọi ổ đĩa, gỡ liên kết junction an toàn, hộp thoại chọn thư mục `IFileOpenDialog`.
- `src/LogHistory.cs`: phân tích, tổng hợp và dọn dẹp lịch sử nhật ký của cả 4 phân hệ.
- `src/SystemCleanup.cs`: tên file rác hệ thống được phép xóa và lệnh Dọn sâu Windows.
- `src/ExtensionCleanup.cs`: nhận diện phiên bản extension VS Code/Cursor đã bị thay thế và đưa vào Thùng rác.
- `src/WindowsUpdate.cs`: kiểm tra trạng thái cập nhật WUA và dọn cache với khởi động lại dịch vụ trong `finally`.
- `src/TempElevation.cs`: khởi chạy lại chính EXE qua UAC để quét/dọn Windows Temp.
- `src/RecycleBin.cs` & `src/ShellRecycleBin.cs`: đo và dọn từng mục Thùng rác trên mọi ổ đĩa qua `SHQueryRecycleBinW` và `IFileOperation` trên luồng STA.
- `src/Program.cs` & `src/MainWindow.xaml`: điều khiển giao diện WPF, xem/lọc danh sách ứng viên, xem lịch sử nhật ký.
- `src/SmokeTests.cs`: kiểm thử tự động giao diện, binding, phân quyền và render ảnh xem trước (`--smoke-test`).
- `tests/*.cs`: kiểm thử đơn vị và tích hợp trên fixture độc lập (`CleanerTests`, `DiscoveryTests`, `CommandTests`, `RecycleBinTests`, `WindowsUpdateTests`, `WorkspaceTests`).
