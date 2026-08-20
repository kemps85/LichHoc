# IUH Schedule

Ứng dụng lịch học IUH chạy hoàn toàn offline trên Windows. App đọc PDF lịch học, hiển thị theo tuần, cho phép thêm/sửa/xóa lịch thủ công, giữ phiên bản PDF để so sánh/hoàn tác, và tạo popup nhắc lịch bằng Windows Task Scheduler.

## Dùng nhanh

### Bản portable

1. Giải nén toàn bộ file ZIP.
2. Chạy `IuhSchedule.App.exe` trong thư mục vừa giải nén.
3. Không xóa file `portable.flag`; file này làm cho dữ liệu được lưu trong thư mục `Data` cạnh app.

Có thể chép nguyên thư mục portable cho bạn bè. Lịch và theme của mỗi người nằm trên máy của người đó.

### Bản cài đặt

1. Chạy `IUH-Schedule-Setup.exe`.
2. Trình cài đặt chép app vào `%LOCALAPPDATA%\Programs\IUH Schedule` và tạo lối tắt trong Start Menu/Desktop.
3. Dữ liệu cá nhân nằm ở `%LOCALAPPDATA%\IUHSchedule` và được giữ lại khi cập nhật app.

## Nhập và cập nhật lịch

- `Nhập PDF`: chọn file lịch IUH. App luôn cho xem số buổi mới, thay đổi, bị bỏ và mục cần kiểm tra trước khi áp dụng.
- Nếu PDF mới khác PDF cũ, app lưu thành một phiên bản mới. `Phiên bản & hoàn tác` quay lại phần lịch PDF trước đó; lịch nhập tay không bị mất.
- Nếu trường đổi bố cục nhưng vẫn còn các tiêu đề/cột chính, bộ đọc dò vị trí cột thay vì dựa vào tọa độ cố định.
- Nếu không nhận diện an toàn, app dừng nhập và giữ nguyên lịch cũ. Khi đó dùng `Thêm lịch thủ công` hoặc thử file PDF khác.
- Ngày thi không có trong PDF có thể thêm tay với loại `Thi / kiểm tra`.

## Lịch thủ công

`Thêm lịch thủ công` mở một cửa sổ riêng. Có thể chọn ngày, loại học thường/online/thực hành/thi, tiết bắt đầu-kết thúc, phòng/link, giảng viên, nhóm, mã lớp, nhắc trước và lặp theo tuần. Bấm một thẻ lịch để sửa hoặc xóa.

## Nhắc lịch Windows

Mở `Nhắc lịch Windows`, thử popup rồi bấm `Đồng bộ Task Scheduler`. Windows Clock không có API công khai ổn định để app khác tự tạo báo thức, nên app dùng Task Scheduler; popup vẫn mở đúng giờ khi app đã tắt. Nếu chuyển thư mục bản portable, hãy đồng bộ lại để Task trỏ tới đường dẫn mới.

## Tùy chỉnh giao diện

- Nền màu đơn, gradient hoặc ảnh cho toàn app.
- Inspector có bốn tab Nền, Hình ảnh, Màu sắc và Sidebar. Opacity của app, bảng lịch, thẻ môn và đường kẻ được chỉnh riêng để chữ không bị mờ theo container.
- Thanh trái mở rộng, chỉ icon, tự động ẩn dạng overlay hoặc ẩn hẳn. Chế độ tự động ẩn không đẩy bảng lịch.
- Thêm ảnh/sticker trong phạm vi thời khóa biểu; kéo, Ctrl + lăn chuột để đổi cỡ, chuột phải để đổi lớp, xoay, crop, khóa hoặc xóa.
- Lưu/khôi phục theme và xuất/nhập file `.iuhtheme`. Gói theme chỉ chứa thiết kế và ảnh, không chứa lịch học.
- Khi đóng cửa sổ, app luôn lưu theme hiện tại rồi hỏi muốn thu nhỏ xuống khay hệ thống hay tắt hoàn toàn. Mở lại app sẽ giữ setup giao diện đã chọn.

## Tự kiểm tra hiệu năng

Mở `Kiểm tra hiệu năng`. App đo cơ sở dữ liệu, so sánh 1.000 sự kiện, đọc hai PDF mẫu nếu tìm thấy, và kiểm tra khả năng dùng Task Scheduler.

## Dành cho phát triển

Yêu cầu .NET SDK 10:

```powershell
dotnet build IuhSchedule.slnx
dotnet test tests\IuhSchedule.Tests\IuhSchedule.Tests.csproj
```

File tiếp tục công việc giữa các phiên Codex/AI: `NEXT-SESSION.md`.
