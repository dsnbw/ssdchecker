# SSDCheck: xem sức khỏe và tuổi thọ ổ đĩa trên Windows

Một tệp `ssdcheck.exe` duy nhất, chạy ngay không cần cài, miễn phí và không cần kích hoạt. Ứng dụng **chỉ đọc** dữ liệu từ ổ. Bên trong có kèm smartctl 7.5 và cơ sở dữ liệu ổ đĩa của smartmontools.

## Sử dụng

- **Giao diện đồ họa:** nhấp đúp `ssdcheck.exe`. Ứng dụng xin quyền quản trị (UAC) một lần, vì Windows chặn lệnh SMART tới ổ SATA và ổ qua USB khi chạy quyền thường. Nếu bạn từ chối, ứng dụng vẫn chạy ở chế độ giới hạn và hiện nút "Chạy với quyền quản trị".
  - **Tổng quan:** thẻ cho mọi ổ đang kết nối. Bấm một thẻ hoặc chọn ổ ở thanh bên để xem **chi tiết**.
  - **Chi tiết:** độ bền còn lại, nhiệt độ (kèm ngưỡng), thời gian bật nguồn (ngày, giờ), số lần cấp nguồn, tổng ghi/đọc, dung lượng, thông tin thiết bị, các chỉ số lỗi, phân vùng, bảng thuộc tính SMART hoặc NVMe log, và báo cáo gốc.
  - **Đơn vị:** mặc định GB, có thêm TB, MB (hệ thập phân) và TiB, GiB (hệ nhị phân). Mỗi giá trị đều kèm dòng quy đổi sang hệ còn lại.
  - **Cắm nóng:** ứng dụng nhận thông báo cắm/rút thiết bị của Windows, và cứ 4 giây kiểm tra lại danh sách ổ. SMART tự làm mới mỗi 5 phút. `F5` hoặc nút "Làm mới" đọc lại ngay.
  - **Xuất báo cáo:** lưu báo cáo đầy đủ của mọi ổ ra tệp `.txt`. Báo cáo có số sê-ri, nên xóa trước khi chia sẻ công khai.
- **Dòng lệnh:** đầu ra là ASCII, đọc được trong mọi code page.

```powershell
.\ssdcheck.exe --all | Out-Host            # tóm tắt mọi ổ
.\ssdcheck.exe --all --full | Out-Host     # kèm báo cáo smartctl -x đầy đủ
.\ssdcheck.exe 3 sat --full | Out-Host     # một ổ (số theo Get-Disk), ép giao thức sat
.\ssdcheck.exe --sources | Out-Host        # xuất mã nguồn, script build và giấy phép
```

Mã thoát: 0 là đọc được dữ liệu, 1 là không đọc được, 2 là sai tham số. Chạy không có tham số sẽ mở giao diện.

## Độ chính xác: lấy số liệu từ đâu, và đã kiểm chứng ra sao

Chỉ số chính chỉ lấy từ **nguồn chuẩn**. Thiết bị không cung cấp thì hiển thị `—`, không đoán và không ghi 0.

| Chỉ số | NVMe (kể cả qua cầu USB JMicron/ASMedia/Realtek) | SATA/ATA (kể cả qua USB-SAT) | SAS/SCSI |
|---|---|---|---|
| Độ bền đã dùng | SMART/Health log 0x02, Percentage Used | Device Statistics 7:8, Percentage Used Endurance Indicator (cờ valid) | Solid State Media log, Percentage Used Endurance |
| Tổng ghi / đọc | Data Units Written / Read × 512.000 B (ổ làm tròn lên, nên hiện là khoảng) | Device Statistics 1:24 / 1:40, số sector logic × kích thước sector | Error counter log, tham số 5 "Total bytes processed" (±0,5 MB) |
| Giờ bật nguồn / số lần cấp nguồn | Power On Hours / Power Cycles | Device Statistics 1:16 / 1:8, nếu không có thì dùng thuộc tính 9 / 12 | Accumulated power on time / start-stop cycles |

**Ổ SATA không có Device Statistics** (đời cũ, trước ACS-3), thứ tự ưu tiên:

1. Đơn vị đã đo thực nghiệm trên chính ổ đó ("Kiểm chứng bộ đếm"). Đây là nguồn đã kiểm chứng.
2. Đơn vị ghi trong tên thuộc tính của drivedb, ví dụ `Host_Writes_32MiB`, `Lifetime_Writes_GiB`, `Total_LBAs_Written`. Chỉ dùng khi ổ khớp một mục riêng trong drivedb; tên mặc định chung của 241/242 bị bỏ qua. Giá trị này hiện kèm "≈" và ghi chú "chưa kiểm chứng".
3. Mọi số liệu ở bước 2 phải qua **kiểm tra tốc độ giao tiếp**: lượng dữ liệu không được vượt tốc độ tối đa (SATA 600 MB/s, SAS 2,4 GB/s, NVMe 32 GB/s) nhân với toàn bộ số giây ổ đã bật. Vượt là đơn vị sai, nên bị loại. Ví dụ SK hynix "Total_Writes_GB" thực ra đếm sector, đọc theo tên sẽ ra 12 EB và bị loại. Nếu chính bộ đếm chuẩn vượt mức đó, thì số giờ bật máy mới là thứ sai (sai đơn vị hoặc bị đặt lại), và ứng dụng không tính trung bình mỗi ngày.

**Trung bình đọc / ghi mỗi ngày:**

- **Theo ngày bật máy:** tổng ÷ (giờ bật máy / 24). Đây là đồng hồ của chính ổ, không phụ thuộc máy bật bao nhiêu giờ mỗi ngày. Khi ổ mới chạy dưới 168 giờ, ứng dụng ghi chú là trung bình chưa ổn định.
- **Theo ngày lịch:** ổ không biết ngày lịch, nên ứng dụng lấy từ lịch sử đọc trên máy này (`history.tsv`), sau ít nhất 1 ngày theo dõi. Kèm theo đó là số giờ máy bật trung bình mỗi ngày.

**Kiểm chứng thực nghiệm ngày 11/12/2026 trên 4 ổ của máy này:** đọc trực tiếp 2 GiB từ `\\.\PhysicalDriveN` (bỏ qua cache) và ghi 1 GiB tệp tạm (ghi xuyên cache, xóa ngay sau đó), rồi so với độ tăng của bộ đếm:

| Ổ | Bộ đếm đọc chuẩn | Bộ đếm ghi chuẩn | Thuộc tính hãng 241/242 |
|---|---|---|---|
| TEAM T253256GB (SATA) | 100,00% | 103,1% | "Total_LBAs_*" thực tế đếm theo khối 32 MiB |
| Colorful SL500 (SATA) | 101,6% | 100,5% | cũng là khối 32 MiB |
| Lexar NM620 (NVMe) | 100,02% | 100,6% | không có |
| SK hynix SC311 (USB SSK) | 100,5% | 100,5% | "Total_*_GB" thực tế đếm sector 512 B |

Phần vượt 100% là truy cập nền của Windows và metadata NTFS. Kết luận:

- Bộ đếm chuẩn chính xác.
- Tên và đơn vị thuộc tính 241/242 trong cơ sở dữ liệu thì **sai với cả 3 ổ SATA**. Các công cụ dựa vào chúng sẽ báo lưu lượng sai.
- Lệch khoảng 7% so với các công cụ khác thường là do GB (10⁹) và GiB (2³⁰). Windows ghi "GB" nhưng thực chất là GiB.

**Bộ đếm 32-bit bị quay vòng (phát hiện trên Colorful SL500):** firmware của một số ổ chỉ lưu bộ đếm sector của Device Statistics bằng 32 bit, nên bộ đếm quay về 0 sau mỗi 2³² sector (2,2 TB). Colorful báo "đã ghi 1,00 TB" dù đã chạy 34.602 giờ và hao mòn 10%. Ứng dụng tự phát hiện bằng **đối chiếu đồng dư 2³²**: tìm đơn vị U và số vòng k sao cho thuộc tính 241/242 × U = (bộ đếm chuẩn + k·2³²) × kích thước sector, với sai lệch nhỏ hơn 1 đơn vị, và **cả 241 lẫn 242 đều phải khớp**. Xác suất khớp ngẫu nhiên khoảng 1/32.768 cho mỗi bộ đếm, tức khoảng 10⁻⁹ cho cả hai. Kết quả với Colorful:

- Đã ghi: 1.956.663.473 + 19 × 2³² sector = **42.783,25 GB**.
- Đã đọc: 15 vòng, **33.598,70 GB**.
- Cả hai khớp thuộc tính 241/242 × 32 MiB với độ lệch nhỏ hơn 1 đơn vị.

TEAM và SK hynix khớp đúng 0 byte, không có vòng quay nào. Nếu một ổ không có thuộc tính hãng để đối chiếu thì không phát hiện được vòng quay; trường hợp đó vẫn hiển thị bộ đếm chuẩn.

**Bộ đếm theo bước 32 MiB (TEAM T253256GB):** 16 bit thấp của bộ đếm sector chuẩn luôn bằng 0, và bộ đếm chuẩn đúng bằng thuộc tính 241/242 × 32 MiB. Nghĩa là ổ chỉ đếm theo từng bước 32 MiB. Khi cả hai bộ đếm khớp tuyệt đối với một đơn vị lớn hơn sector, ứng dụng hiển thị lưu lượng dạng khoảng [N × 32 MiB, (N + 1) × 32 MiB), ví dụ 455,20 – 455,23 GB, thay vì một con số giả chính xác.

**Chỉ số hao mòn không phải hao mòn (TEAM T253256GB, firmware HT3C09B7):** ô chuẩn "Percentage Used" (Device Statistics 7:8) báo 62%, dù ổ mới ghi 455 GB (1,78 lần dung lượng). Kiểm chứng thực nghiệm ngày 12/12/2026:

| Bước | 7:8 | Phân vùng N: đã dùng | Thuộc tính 241 |
|---|---|---|---|
| Ban đầu | 62 | 62,05% | 13.566 |
| Ghi tệp 10 GiB | 65 | 66,24% | 13.887 (+10,03 GiB) |
| Xóa tệp + TRIM | 62 | 62,05% | 13.888 |

Giá trị này còn dao động 61 ↔ 62 khi không ghi gì, và không đổi theo nhiệt độ. Firmware ghi **tỉ lệ dung lượng đang chứa dữ liệu** vào ô hao mòn. Ứng dụng tự nhận ra trường hợp này theo ba cách. Chỉ cần một trong ba là đủ để coi con số không phải hao mòn:

1. **Giới hạn vật lý.** NAND chỉ mòn khi bị ghi. Lấy giới hạn rộng (khuếch đại ghi 20 lần, NAND chỉ chịu 200 chu kỳ) thì lượng ghi đã có gây hao mòn tối đa bằng 10 × (tổng ghi / dung lượng) %. Nếu chỉ số vượt mức đó cộng thêm 5 điểm thì không thể là hao mòn.
2. **Chỉ số giảm.** Hao mòn thật không bao giờ giảm. Ứng dụng lưu mốc đọc đầu tiên và giá trị cao nhất từng thấy tại `%LOCALAPPDATA%\SSDCheck\history.tsv`.
3. **Trùng tỉ lệ chiếm dụng.** Nếu chỉ số lệch không quá 2,5 điểm so với phần trăm dung lượng các phân vùng đang dùng, ứng dụng nêu rõ điều đó trong phần lý do.

Khi đó các cảnh báo độ bền dựa trên ô này bị bỏ, và phần "Lưu ý" nêu đủ bằng chứng.

**Độ bền thật của TEAM, đo từ bộ đếm NAND.** Controller là Yeestor YS9085: nhật ký riêng 0xA0 của ổ chứa chuỗi `YS9085N8.00.00.85.576`. Ổ này chưa có trong drivedb, kể cả bản master ngày 12/12/2026. Ý nghĩa thuộc tính được xác định bằng cách ghi tệp 40 GiB, rồi xóa và chạy TRIM:

| Thuộc tính | Trước | Sau 40 GiB | Sau xóa + TRIM | Ý nghĩa |
|---|---|---|---|---|
| 241 | 13.892 | 15.176 (+40,1 GiB) | 15.177 | Tổng ghi của máy, đơn vị 32 MiB |
| 161 | 15.972 | 20.068 | 15.972 | Số khối đang chứa dữ liệu (~10 MB/khối), là nguồn của "62%" |
| 165 / 166 / 167 | 17 / 1 / 6 | 19 / 1 / 7 | 19 / 1 / 7 | Số lần xóa NAND cao nhất / thấp nhất / trung bình |
| 169 | 100 | 100 | 100 | Tuổi thọ còn lại (%) |

Trung bình mới 7 lần xóa mỗi khối, trong khi NAND rẻ nhất (QLC) cũng chịu khoảng 1.000 chu kỳ, nên hao mòn ≤ 0,7%. Con số này khớp với 169 = 100%. Các tên này được ghi vào **`drivedb-ssdcheck.h`**, cơ sở dữ liệu bổ sung nhúng trong EXE và nạp bằng `-B +drivedb-ssdcheck.h`, được tìm trước drivedb chính. Tệp này chỉ chứa các thuộc tính đã đo kiểm, kèm ghi chú cách đo.

**Độ bền khi chỉ số chuẩn thiếu hoặc sai (mọi ổ SATA).** Ứng dụng dùng thuộc tính hãng có tên rõ nghĩa trong một mục riêng của drivedb hoặc drivedb-ssdcheck.h. Ổ không có trong cơ sở dữ liệu nào thì không diễn giải. Thứ tự tin cậy:

1. Phần trăm ghi rõ trong tên (`Remaining_Lifetime_Perc`, `Percent_Lifetime_Used`…), hoặc số lần xóa trung bình chia cho số lần xóa định mức.
2. Giá trị chuẩn hóa của tên rõ nghĩa (`Percent_Lifetime_Remain`, `SSD_Life_Left`).
3. Tên mặc định của smartctl (177 `Wear_Leveling_Count`, 233 `Media_Wearout_Indicator`), có ghi chú "độ tin cậy thấp".

Mọi ứng viên đều phải qua giới hạn vật lý theo lượng ghi. Ứng dụng hiện rõ nguồn và kết quả đối chiếu với số lần xóa NAND. Nếu chỉ số chuẩn tồn tại nhưng lệch quá 25 điểm so với chỉ số hãng mức 1, ứng dụng ghi chú để người dùng theo dõi.

**Các chỉ số sử dụng:** tổng ghi so với dung lượng ("số lần ghi đầy ổ"), lượng ghi trung bình mỗi ngày bật máy, và mức thay đổi kể từ lần đọc đầu tiên trên máy này.

**Kiểm chứng ngay trong ứng dụng:** vào Chi tiết → Nâng cao → **Kiểm chứng bộ đếm**. Ứng dụng đọc thử 1 GiB (không ghi gì lên ổ), báo sai lệch của bộ đếm chuẩn, rồi đo đơn vị thật của thuộc tính 242. Đơn vị đo được lưu tại `%LOCALAPPDATA%\SSDCheck\calibration.tsv` và dùng vào hai việc:

1. Đối chiếu chéo với bộ đếm chuẩn, hiện trong thẻ "Chỉ số lỗi và an toàn".
2. Thay thế, có ghi rõ nguồn, khi ổ thiếu bộ đếm chuẩn hoặc khi chạy thiếu quyền.

Script `verify-counters.ps1` chạy cùng phép đo đọc từ dòng lệnh.

**Giới hạn không thể vượt qua:**

- Phần trăm độ bền là ước tính của nhà sản xuất, không phải ngày hỏng.
- Số lần cấp nguồn là bộ đếm của ổ, không phải số lần Windows khởi động.
- Ổ chỉ báo thời gian theo giờ, nên không có phút.
- Không phần mềm nào lấy được bộ đếm mà firmware, box USB hay RAID không chuyển tiếp.

## Đánh giá sức khỏe và cảnh báo

| Mức | Khi nào |
|---|---|
| **Nguy hiểm** (đỏ) | SMART FAILING; thuộc tính tiền hỏng đang dưới ngưỡng; NVMe Critical Warning (dự phòng, độ tin cậy, chỉ đọc…); dự phòng dưới ngưỡng; nhiệt độ đạt ngưỡng tới hạn |
| **Cần kiểm tra** (cam) | Sector đã tái phân bổ, đang chờ tái phân bổ hoặc không sửa được; lỗi toàn vẹn dữ liệu NVMe; thuộc tính từng chạm ngưỡng; self-test lỗi; nhiệt độ đạt giới hạn vận hành; NVMe cảnh báo nhiệt; độ bền còn ≤ 10% hoặc đã dùng hết |
| **Chưa đủ dữ liệu** (xám) | Không đọc được trạng thái SMART tổng thể |
| **Tốt** (xanh) | Không có dấu hiệu nào ở trên trong các chỉ số đọc được |

Các ghi chú như "SMART suy ra từ kiểm tra thuộc tính" (box USB) hay "một số nhật ký không đọc được" được hiển thị kèm nhưng không hạ mức đánh giá. Ngưỡng 10% là mức nhắc của ứng dụng, không phải dự báo hỏng.

## USB, box và giao thức

Ở chế độ `auto`, smartctl tự nhận dạng. Nếu box USB không được nhận dạng, hoặc chỉ trả lệnh SCSI, ứng dụng tự thử `sat`, là chuẩn SCSI/ATA Translation và được bridge không hỗ trợ từ chối một cách an toàn. Sau đó, **chỉ khi** VID của bridge khớp, ứng dụng thử lệnh NVMe riêng của hãng: JMicron 152d → `sntjmicron`, ASMedia 174c → `sntasmedia`, Realtek 0bda → `sntrealtek`. Có thể chọn giao thức thủ công trong mục Nâng cao.

## Tương thích Windows

- **Hệ điều hành:** Windows 7 SP1, 8, 8.1, 10 và 11, bản 64-bit (x64; ARM64 qua giả lập x64).
- **.NET:** cần .NET Framework 4.5 trở lên. Windows 8 trở đi đã có sẵn; Windows 7 cần cài thêm.
- **Bản build:** dùng reference assemblies .NET 4.5, kèm manifest khai báo supportedOS từ Windows 7 đến 11, DPI-aware và asInvoker.
- **Windows 7:** không có `MSFT_Disk`/`MSFT_Partition`, nên ứng dụng dùng Win32_DiskDrive, Win32_DiskPartition và Win32_LogicalDisk thay thế.
- **Windows 32-bit:** ứng dụng báo rõ lý do không chạy được, vì smartctl đi kèm là bản x64.

## Build lại

Cài bản Windows x64 chính thức của smartmontools 7.5 (script kiểm tra hash), rồi chạy:

```powershell
powershell -STA -File .\make-icon.ps1   # (tùy chọn) vẽ lại ssdcheck.ico từ vector
powershell -File .\build.ps1            # csc.exe có sẵn trong Windows; không cần Visual Studio
powershell -File .\check-units.ps1      # kiểm thử đơn vị: quy đổi, khoảng NVMe, mức sức khỏe, cắm/rút
powershell -File .\check-report.ps1     # kiểm tra báo cáo trên các ổ đang gắn (chạy quyền quản trị)
powershell -File .\check-transport.ps1 -SataDisk 0 -UsbSatDisk 3
powershell -File .\verify-counters.ps1  # đo thực nghiệm bộ đếm đọc (chỉ đọc; quyền quản trị)
```

Các tệp mã nguồn:

- `SsdCheck.cs`: lõi đọc và đánh giá, CLI.
- `Dashboard.cs` và `Dashboard.xaml`: giao diện WPF.
- `app.manifest`.
- `make-icon.ps1`.

`ssdcheck.cpp` là bản nguyên mẫu cũ (chỉ NVMe), không dùng để build. Phần frontend theo giấy phép 0BSD. smartctl đi kèm theo GPL-2.0-or-later; mã nguồn và giấy phép đi cùng EXE (`--sources`).

## Lịch sử

- **Phiên Antigravity:** dịch ngược SSDlife ra các thư mục `decompiled*` và `dump`. Đây chỉ là tài liệu tham khảo, không được dùng.
- **Phiên ChatGPT/Codex (11/12/2026):** viết lõi smartctl và GUI đầu tiên. Phiên dừng khi mã nguồn **không biên dịch được** (CS0121 ở phần đánh giá sức khỏe), nên EXE khi đó vẫn là bản cũ.
- **Bản hiện tại:** viết lại lõi và giao diện, sửa lỗi biên dịch và các lỗi tiềm ẩn, thêm kiểm chứng bộ đếm thực nghiệm.
