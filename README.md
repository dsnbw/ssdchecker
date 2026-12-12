# SSDCheck cho Windows

- **Ổ đĩa hỗ trợ:** Đọc SMART từ ổ SATA, NVMe và SAS/SCSI. Với ổ gắn qua USB, SSDCheck tự dò giao thức nếu bộ chuyển đổi hỗ trợ chuyển tiếp lệnh SMART.
- **Sức khỏe và cảnh báo:** Xếp từng ổ vào một trong bốn mức: Tốt, Chưa đủ dữ liệu, Cần kiểm tra hoặc Nguy hiểm. Hiển thị nguyên nhân như nhiệt độ vượt ngưỡng, sector lỗi, lỗi toàn vẹn dữ liệu NVMe hoặc độ bền còn không quá 10%.
- **Độ bền và thời gian hoạt động:** Hiển thị phần trăm độ bền còn lại theo ước tính của ổ, nhiệt độ, số giờ hoạt động và số lần cấp nguồn khi thiết bị cung cấp các chỉ số này.
- **Dữ liệu đọc/ghi:** Hiển thị tổng lượng dữ liệu đã đọc và đã ghi, trung bình mỗi 24 giờ hoạt động và trung bình theo ngày lịch sau ít nhất một ngày theo dõi. Có thể đổi giữa MB, GB, TB, GiB và TiB.
- **Phân vùng và dữ liệu SMART gốc:** Xem ký tự ổ, nhãn và dung lượng đã dùng của từng phân vùng; mở bảng thuộc tính SMART của ổ ATA hoặc nhật ký sức khỏe NVMe.
- **Theo dõi nhiều ổ:** Nhận biết khi cắm hoặc rút ổ, tự cập nhật SMART mỗi 5 phút và cho phép làm mới ngay bằng `F5`.
- **Báo cáo và dòng lệnh:** Xuất báo cáo `.txt` cho tất cả ổ. Dùng `ssdcheck.exe --all` để xem tóm tắt hoặc `ssdcheck.exe --all --full` để xem cả dữ liệu SMART gốc. Báo cáo có chứa số sê-ri của ổ.
