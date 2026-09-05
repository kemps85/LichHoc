# IUH Schedule

Ứng dụng lịch học IUH chạy hoàn toàn offline trên Windows. App đọc PDF lịch học, hiển thị theo tuần, cho phép thêm/sửa/xóa lịch thủ công, giữ phiên bản PDF để so sánh/hoàn tác, và tạo popup nhắc lịch bằng Windows Task Scheduler.

## Dùng nhanh

### Bản portable

1. Giải nén toàn bộ file ZIP.
2. Chạy `IuhSchedule.App.exe` trong thư mục vừa giải nén.
3. Dữ liệu mặc định được lưu ở `%LOCALAPPDATA%\IUHSchedule`, không nằm trong thư mục gói app. `portable.flag` là marker tương thích của gói, không còn là công tắc đổi data root.

Có thể chép nguyên thư mục portable cho bạn bè. Lịch và theme của mỗi người nằm trên máy của người đó. Khi cần profile riêng để test hoặc chạy nhiều bản, dùng `--data-root <thư-mục>` hoặc biến môi trường `IUH_SCHEDULE_DATA_ROOT`.

### Bản cài đặt

1. Trong thư mục gói, chạy `Install-IUHSchedule.cmd` (hoặc `Install-IUHSchedule.ps1`).
2. Trình cài đặt kiểm tra hash, chép app theo kiểu staging, giữ bản sao phiên bản cũ, rồi tạo lối tắt trong Start Menu/Desktop.
3. Nếu bản cập nhật có lỗi, chạy `Rollback-IUHSchedule.ps1` trong `%LOCALAPPDATA%\IUHSchedule\Tools` để phục hồi bản sao gần nhất.
4. Dữ liệu cá nhân nằm ở `%LOCALAPPDATA%\IUHSchedule` và được giữ lại khi cập nhật/gỡ app.

## Nhập và cập nhật lịch

- `Nhập PDF`: chọn file lịch IUH. App luôn cho xem số buổi mới, thay đổi, bị bỏ và mục cần kiểm tra trước khi áp dụng.
- Nếu PDF mới khác PDF cũ, app lưu thành một phiên bản mới. `Phiên bản & hoàn tác` quay lại phần lịch PDF trước đó; lịch nhập tay không bị mất.
- Khi áp dụng PDF, app giữ đúng snapshot PDF đã phân tích trong `ImportedFiles` dưới data root và ghi manifest hash; file gốc người dùng chọn không bị ghi đè.
- Nếu trường đổi bố cục nhưng vẫn còn các tiêu đề/cột chính, bộ đọc dò vị trí cột thay vì dựa vào tọa độ cố định.
- Nếu không nhận diện an toàn, app dừng nhập và giữ nguyên lịch cũ. Khi đó dùng `Thêm lịch thủ công` hoặc thử file PDF khác.
- Ngày thi không có trong PDF có thể thêm tay với loại `Thi / kiểm tra`.

## Lịch thủ công

`Thêm lịch thủ công` mở một cửa sổ riêng. Có thể chọn ngày, loại học thường/online/thực hành/thi, tiết bắt đầu-kết thúc, phòng/link, giảng viên, nhóm, mã lớp, nhắc trước và lặp theo tuần. Bấm một thẻ lịch để sửa hoặc xóa.

## Nhắc lịch Windows

Mở `Nhắc lịch Windows`, thử popup rồi bấm `Đồng bộ Task Scheduler`. Windows Clock không có API công khai ổn định để app khác tự tạo báo thức, nên app dùng Task Scheduler; popup vẫn mở đúng giờ khi app đã tắt và âm thanh lặp lại cho đến khi bấm `Đã biết`. Tác vụ được đặt trong namespace riêng theo thư mục dữ liệu, nên bản portable và bản cài đặt không xóa nhầm task của nhau. Có thể bật `Tự đồng bộ reminder sau khi nhập/sửa/xóa/hoàn tác lịch`; tùy chọn này là opt-in và mặc định tắt. Nếu chuyển thư mục bản portable, hãy đồng bộ lại để Task trỏ tới đường dẫn mới.

## Tùy chỉnh giao diện

- Nền màu đơn, gradient hoặc ảnh cho toàn app.
- Inspector có bốn tab Nền, Hình ảnh, Màu sắc và Sidebar. Opacity của app, bảng lịch, thẻ môn và đường kẻ được chỉnh riêng để chữ không bị mờ theo container.
- Thanh trái mở rộng, chỉ icon, tự động ẩn dạng overlay hoặc ẩn hẳn. Chế độ tự động ẩn không đẩy bảng lịch.
- Thêm ảnh/sticker trong phạm vi thời khóa biểu; kéo, Ctrl + lăn chuột để đổi cỡ, chuột phải để đổi lớp, xoay, crop, khóa hoặc xóa.
- Lưu/khôi phục theme và xuất/nhập file `.iuhtheme`. Gói theme chỉ chứa thiết kế và ảnh, không chứa lịch học.
- Backup UserData được hash-validate và khôi phục cần xem trước/xác nhận; restore luôn tạo safety backup trước khi thay thế dữ liệu.
- Khi đóng cửa sổ, app luôn lưu theme hiện tại rồi hỏi muốn thu nhỏ xuống khay hệ thống hay tắt hoàn toàn. Mở lại app sẽ giữ setup giao diện đã chọn.

### Sao lưu và khôi phục UserData bằng CLI

Các lệnh backup/restore chỉ thao tác đúng data root được chỉ định; lệnh `restore` luôn tạo preview
nội bộ và bắt buộc có `--confirm`:

```powershell
dotnet .\tools\IuhSchedule.Cli\bin\Release\net10.0\IuhSchedule.Cli.dll backup .\profile.iuhbackup --data-root .\qa-data
dotnet .\tools\IuhSchedule.Cli\bin\Release\net10.0\IuhSchedule.Cli.dll restore-preview .\profile.iuhbackup --data-root .\qa-data
dotnet .\tools\IuhSchedule.Cli\bin\Release\net10.0\IuhSchedule.Cli.dll restore .\profile.iuhbackup --confirm --data-root .\qa-data
```

Restore từ archive khác root là thao tác có chủ ý: hãy kiểm tra
`SourceDataRoot`, `TargetDataRoot`, số file và dung lượng của preview trước khi
chạy lệnh xác nhận. Không chạy restore khi app đang ghi cùng UserData.

## Tự kiểm tra hiệu năng

Mở `Kiểm tra hiệu năng`. App đo cơ sở dữ liệu, so sánh 1.000 sự kiện, đọc hai PDF mẫu nếu tìm thấy, và kiểm tra khả năng dùng Task Scheduler.

## Dành cho phát triển

Yêu cầu .NET SDK 10:

```powershell
dotnet build IuhSchedule.slnx
dotnet test tests\IuhSchedule.Tests\IuhSchedule.Tests.csproj
```

Để tạo gói portable self-contained win-x64 và kiểm tra hash:

```powershell
pwsh -NoProfile -File .\packaging\Publish-IUHSchedule.ps1 -OutputDirectory .\artifacts\publish\win-x64-current -Force
pwsh -NoProfile -File .\packaging\Verify-IUHSchedulePackage.ps1 -PackageDirectory .\artifacts\publish\win-x64-current
```

Gói hợp lệ phải có `Install-IUHSchedule.ps1`, `Uninstall-IUHSchedule.ps1`,
`Rollback-IUHSchedule.ps1` và `Verify-IUHSchedulePackage.ps1`; gói chỉ chứa
12 file allow-list, không chứa DB/UserData. Publish dùng staging rồi đổi
thư mục package sau khi verifier pass, nên lỗi publish không xóa gói cũ.

File tiếp tục công việc giữa các phiên Codex/AI: `NEXT-SESSION.md`.
