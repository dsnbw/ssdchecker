// SSDCheck WPF dashboard (XAML loaded at runtime from the embedded Dashboard.xaml).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

static partial class SsdCheck {
    static SolidColorBrush Paint(string hex) { var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex); brush.Freeze(); return brush; }
    static readonly Brush GoodInk = Paint("#15803D"), GoodBack = Paint("#E8F6EE"), InfoInk = Paint("#475569"), InfoBack = Paint("#EEF1F5"),
        WarnInk = Paint("#B45309"), WarnBack = Paint("#FEF4E4"), BadInk = Paint("#B91C1C"), BadBack = Paint("#FDECEC"),
        BusyInk = Paint("#2563EB"), BusyBack = Paint("#EAF1FE"), TextInk = Paint("#17212B"), MuteInk = Paint("#94A3B8");

    public sealed class FactItem {
        public string Label { get; set; } public string Value { get; set; } public string Note { get; set; } public Brush Tone { get; set; }
        public Visibility NoteVisibility { get { return string.IsNullOrEmpty(Note) ? Visibility.Collapsed : Visibility.Visible; } }
    }
    public sealed class VolumeItem {
        public string Name { get; set; } public string Path { get; set; } public string Kind { get; set; } public double Percent { get; set; } public Brush Tone { get; set; } public string Usage { get; set; }
    }

    public sealed class DriveItem : INotifyPropertyChanged {
        public uint Number;
        public string Name, Identity, Mode = "auto";
        public Snapshot Data;
        public bool Pending;
        public int Epoch;
        public int Places = 9;
        public static bool Admin = true;
        public event PropertyChangedEventHandler PropertyChanged;
        public void Update() { var handler = PropertyChanged; if (handler != null) handler(this, new PropertyChangedEventArgs(null)); }
        public override string ToString() { return "Ổ " + Number + " · " + Title; }

        bool Ready { get { return Data != null && !Data.Failed; } }
        // -1 loading, 0 good, 1 insufficient / unreadable, 2 check, 3 critical
        public int Level { get { return Data == null ? -1 : Data.Failed || Data.Assessment == null ? 1 : Data.Assessment.Level; } }
        public Brush Tone { get { return new[] { BusyInk, GoodInk, InfoInk, WarnInk, BadInk }[Level + 1]; } }
        public Brush BadgeBack { get { return new[] { BusyBack, GoodBack, InfoBack, WarnBack, BadBack }[Level + 1]; } }
        public string Badge { get { return Data == null ? "Đang đọc…" : Data.Failed ? "Không đọc được" : new[] { "Tốt", "Chưa đủ dữ liệu", "Cần kiểm tra", "Nguy hiểm" }[Level]; } }
        public string Verdict { get { return Data == null ? "Đang đọc dữ liệu SMART…" : Data.Failed ? "Không đọc được SMART của ổ này" : new[] { "Tình trạng tốt", "Chưa đủ dữ liệu để kết luận", "Cần kiểm tra", "Cần xử lý ngay" }[Level]; } }

        public string Title { get { return Data != null && Data.Model != null ? Data.Model : string.IsNullOrWhiteSpace(Name) ? "Ổ " + Number : Name.Trim(); } }
        public string Short {
            get {
                var parts = new List<string> { "Ổ " + Number };
                if (Data != null && Data.Bus != null) parts.Add(Data.Bus);
                if (Data != null && Data.Capacity.HasValue) parts.Add(ViMetric(Data.Capacity.Value, 9));
                if (Data != null && Data.IsRotational) parts.Add("HDD");
                return string.Join(" · ", parts);
            }
        }
        public string Meta {
            get {
                if (Data == null) return "Ổ số " + Number + " · đang đọc…";
                return Join("   ·   ", "Ổ số " + Number, Data.Kind, Data.Bus == null ? null : "Kết nối " + Data.Bus, Data.Firmware == null ? null : "Firmware " + Data.Firmware, "Đọc lúc " + Data.Time.ToString("HH:mm:ss"));
            }
        }
        public string[] Reasons {
            get {
                if (Data == null) return new string[0];
                if (Data.Failed) {
                    var list = new List<string> { "Phản hồi của thiết bị: " + (Data.Error ?? "không rõ") };
                    if (!Admin) list.Add("Đang chạy với quyền thường: Windows chặn lệnh SMART tới ổ này. Bấm “Chạy với quyền quản trị”.");
                    if (string.Equals(Data.Bus, "USB", StringComparison.OrdinalIgnoreCase)) list.Add("Box/cầu USB có thể không chuyển tiếp lệnh SMART. Thử chọn giao thức trong mục Nâng cao (sat cho SATA, sntjmicron/sntasmedia/sntrealtek cho NVMe).");
                    return list.ToArray();
                }
                var reasons = Data.Assessment.Reasons.Select(r => "• " + r.Vi).ToList();
                if (reasons.Count == 0) reasons.Add(Data.Health == "true" ? "SMART tổng thể: ĐẠT. Không thấy dấu hiệu bất thường trong các chỉ số đọc được." : "Không thấy dấu hiệu bất thường trong các chỉ số đọc được.");
                return reasons.ToArray();
            }
        }
        public string[] Notes { get { return Ready ? Data.Assessment.Notes.Select(r => "Lưu ý: " + r.Vi).ToArray() : new string[0]; } }
        public string Headline {
            get {
                if (Data == null) return "Đang đọc dữ liệu SMART…";
                if (Data.Failed) return "Không đọc được SMART. " + (!Admin ? "Cần quyền quản trị." : "Xem chi tiết.");
                return Data.Assessment.Reasons.Count == 0 ? (Data.Health == "true" ? "SMART đạt · không có dấu hiệu bất thường" : "Không có dấu hiệu bất thường") : Data.Assessment.Reasons.OrderByDescending(r => r.Level).First().Vi;
            }
        }

        // An indicator proven not to be wear (see SsdCheck.Usage) is not shown as remaining endurance; when the standard
        // indicator is missing or disproven, a vendor attribute estimate (SsdCheck.VendorWear) is shown with its source.
        bool Doubtful { get { return Ready && Data.Used.HasValue && Data.WearIssue != null; } }
        bool FromVendor { get { return Ready && (!Data.Used.HasValue || Doubtful) && Data.VendorUsed.HasValue; } }
        BigInteger? UsedShown { get { return !Ready ? null : FromVendor ? Data.VendorUsed : Data.Used.HasValue && !Doubtful ? Data.Used : null; } }
        BigInteger? Remaining { get { return UsedShown.HasValue ? BigInteger.Max(0, 100 - UsedShown.Value) : (BigInteger?)null; } }
        public string Wear { get { return Remaining.HasValue ? Remaining + "%" : Doubtful ? "Không rõ" : "—"; } }
        public double WearValue { get { return Remaining.HasValue ? (double)Remaining.Value : 0; } }
        public Brush WearTone { get { return !Remaining.HasValue ? (Doubtful ? InfoInk : MuteInk) : Remaining.Value.IsZero ? BadInk : !Gt(Remaining, 10) ? WarnInk : GoodInk; } }
        public string WearCaption {
            get {
                if (!Ready) return "";
                if (FromVendor) return "Đã dùng " + Data.VendorUsed + "% · theo thuộc tính SMART" + (Data.WearInverted ? " (ô 7:8 báo ngược % còn lại)" : Doubtful ? " (ô chuẩn bị sai)" : "");
                if (Doubtful) return "Firmware báo " + Data.Used + "% nhưng không phải hao mòn thật";
                if (Data.Used.HasValue) return "Đã dùng " + Data.Used + (Is(Data.Used, 255) ? "+" : "") + "% · " + (Data.IsNvme ? "NVMe Percentage Used" : Data.IsAta ? "ATA Device Statistics" : "SCSI endurance");
                return Data.IsRotational ? "HDD: không có chỉ số hao mòn NAND" : "Ổ không cung cấp chỉ số hao mòn";
            }
        }
        public string WearDetail {
            get {
                if (!Ready) return "";
                if (FromVendor) return "Theo " + Data.VendorWearVi + ". " + (Data.WearInverted ? "Ô chuẩn 7:8 báo " + Data.Used + "% là % còn lại bị ghi ngược." : Doubtful ? "Ô chuẩn báo " + Data.Used + "% nhưng không phải hao mòn." : "Ổ không có chỉ số chuẩn.")
                    + (Data.VendorWearRank >= 3 ? " Độ tin cậy thấp: tên thuộc tính là tên mặc định." : "");
                if (Doubtful) return "Ô Percentage Used của firmware báo " + Data.Used + "% nhưng đã được chứng minh không phải hao mòn" + (Data.WearLimit.HasValue ? " (lượng ghi chỉ gây tối đa ~" + Data.WearLimit + "%)" : "") + ". Ổ không có thuộc tính hãng nào đủ tin cậy để thay thế. Xem phần Lưu ý.";
                if (Data.Used.HasValue) return "Đã dùng " + Data.Used + (Is(Data.Used, 255) ? "+" : "") + "% theo " + Data.WearSource + ". Ước tính của nhà sản xuất, không phải dự báo ngày hỏng.";
                return Data.IsRotational ? "Ổ cơ (HDD) không có chỉ số hao mòn NAND; xem các chỉ số lỗi." : "Ổ/box không cung cấp chỉ số chuẩn, và không có thuộc tính hãng nào được nhận diện đáng tin.";
            }
        }
        public string Temp { get { return Ready && Data.Temp.HasValue ? Data.Temp + " °C" : "—"; } }
        public Brush TempTone { get { return !Ready || !Data.Temp.HasValue ? MuteInk : Data.TempCrit.HasValue && Data.Temp >= Data.TempCrit ? BadInk : Data.TempWarn.HasValue && Data.Temp >= Data.TempWarn ? WarnInk : TextInk; } }
        public string TempDetail {
            get {
                if (!Ready) return "";
                var parts = new List<string>();
                if (Data.TempMax.HasValue) parts.Add("Cao nhất từng ghi nhận " + Data.TempMax + " °C");
                if (Data.TempWarn.HasValue) parts.Add("Giới hạn vận hành " + Data.TempWarn + " °C");
                if (Data.TempCrit.HasValue) parts.Add("Tới hạn " + Data.TempCrit + " °C");
                return parts.Count == 0 ? (Data.Temp.HasValue ? "Ổ không báo ngưỡng nhiệt" : "Ổ không báo nhiệt độ") : string.Join(" · ", parts);
            }
        }
        public string PowerOn { get { return Ready && Data.Hours.HasValue ? Vi(Data.Hours.Value / 24) + " ngày " + (Data.Hours.Value % 24) + " giờ" : "—"; } }
        public string PowerOnDetail {
            get {
                if (!Ready || !Data.Hours.HasValue) return "";
                var years = Data.Hours.Value * 100 / 8766;
                return "Tổng " + Vi(Data.Hours.Value) + " giờ" + (Ge(years, 100) ? " · ≈ " + (years / 100) + "," + (years % 100).ToString("D2") + " năm" : "") + " · ổ chỉ báo theo giờ";
            }
        }
        public string Cycles { get { return Ready && Data.Cycles.HasValue ? Vi(Data.Cycles.Value) : "—"; } }
        string Display(Amount amount) {
            if (amount == null) return "—";
            if (amount.Unverified) return "≈ " + ViMetric(amount.Low, Places);
            if (amount.Low == amount.High) return ViMetric(amount.High, Places);
            // NVMe/vendor counters are ranges; when the range is narrower than the display step (0.01 unit), show its midpoint.
            BigInteger step = Places > 0 ? BigInteger.Pow(10, Places - 2) : BigInteger.Pow(2, -Places) / 100;
            if (amount.High - amount.Low < step) return "≈ " + ViMetric((amount.Low + amount.High) / 2, Places);
            return ViMetric(amount.Low, Places) + " – " + ViMetric(amount.High, Places);
        }
        // Cross-check line: the other unit system (decimal GB vs binary GiB, which Windows and many tools label "GB").
        string Other(BigInteger bytes) { return Places > 0 ? ViMetric(bytes, Places == 12 ? -40 : Places == 9 ? -30 : -20) : ViMetric(bytes, Places == -40 ? 12 : 9); }
        string Detail(Amount amount) {
            if (!Ready) return "";
            if (amount == null) return Data.IsAta ? "Ổ không có bộ đếm chuẩn (Device Statistics). Dùng “Kiểm chứng bộ đếm” ở mục Nâng cao để đo đơn vị thuộc tính của hãng." : "Ổ không cung cấp bộ đếm chuẩn";
            string other = "= " + Other(amount.High);
            if (amount.Wraps.Sign > 0) return other + " · khôi phục: bộ đếm chuẩn 32-bit quay vòng " + amount.Wraps + " lần → " + amount.Wraps + " × 2³² + " + Vi(amount.StdRaw) + " sector × " + amount.UnitBytes + " B; xác minh bằng thuộc tính " + amount.VendorId + " = " + Vi(amount.VendorRaw) + " × " + Unit(amount.VendorUnit) + " (lệch " + Vi(BigInteger.Abs(amount.Residual)) + " B)";
            if (amount.VerifiedDb) return other + " · thuộc tính hãng " + amount.VendorId + " “" + amount.VendorName + "” = " + Vi(amount.Units) + " × " + Unit(amount.UnitBytes) + " (đơn vị đã kiểm chứng trong cơ sở dữ liệu SSDCheck)";
            if (amount.Unverified) return other + " · thuộc tính hãng " + amount.VendorId + " “" + amount.VendorName + "” = " + Vi(amount.Units) + " × " + Unit(amount.UnitBytes) + "; đơn vị ước tính theo drivedb/bộ điều khiển, CHƯA đo trực tiếp. Bấm “Kiểm chứng bộ đếm” (mục Nâng cao) để xác minh.";
            if (!amount.Vendor && amount.UnitBytes == 1000000) return other + " · nhật ký lỗi SCSI, tổng byte đã xử lý (chuẩn SPC), chính xác đến ±0,5 MB";
            if (amount.Step.Sign > 0) return other + " · ổ chỉ đếm theo bước " + Unit(amount.Step) + ": " + Vi(amount.Low / amount.Step) + " bước (≥ " + Vi(amount.Low) + " B, < " + Vi(amount.High + 1) + " B); khớp tuyệt đối thuộc tính 241/242";
            if (amount.Vendor) return other + " · thuộc tính hãng " + Vi(amount.Units) + " × " + Unit(amount.UnitBytes) + " (đơn vị đo thực nghiệm " + amount.Calibrated.ToString("dd/MM/yyyy") + ")";
            if (Data.IsNvme) return other + " · " + Vi(amount.Units) + " đơn vị × 512.000 B (ổ làm tròn lên)";
            return other + " · " + Vi(amount.Units) + " sector × " + amount.UnitBytes + " B";
        }
        // Compact form for the overview cards: a range shows its midpoint (the detail page shows the full range).
        string Compact(Amount amount) { return amount == null ? "—" : amount.Low == amount.High && !amount.Unverified ? ViMetric(amount.High, Places) : "≈ " + ViMetric(Mid(amount), Places); }
        public string WrittenShort { get { return Ready ? Compact(Data.Written) : "—"; } }
        public string ReadShort { get { return Ready ? Compact(Data.Read) : "—"; } }
        public string Written { get { return Ready ? Display(Data.Written) : "—"; } }
        public string Read { get { return Ready ? Display(Data.Read) : "—"; } }
        // Averages per day: TB/TiB would round typical daily traffic to 0,00, so those settings show GB/GiB here.
        int DayPlaces { get { return Places == 12 ? 9 : Places == -40 ? -30 : Places; } }
        public string WritePerDay { get { return Ready && Data.WritePerDay.HasValue ? ViMetric(Data.WritePerDay.Value, DayPlaces) : "—"; } }
        public string ReadPerDay { get { return Ready && Data.ReadPerDay.HasValue ? ViMetric(Data.ReadPerDay.Value, DayPlaces) : "—"; } }
        string PerDayDetail(Amount amount, BigInteger? calendar) {
            if (!Ready) return "";
            if (amount == null) return "Không có bộ đếm lưu lượng để tính";
            if (Data.RateIssue) return "Không tính: số giờ bật máy của ổ không hợp lý so với lưu lượng (xem Lưu ý)";
            if (!Gt(Data.Hours, 0)) return "Ổ không báo thời gian bật máy";
            var text = "Theo " + Ratio(Data.Hours.Value, 24) + " ngày bật máy (24 giờ ổ có điện = 1 ngày)" + (amount.Unverified ? " · từ thuộc tính chưa kiểm chứng" : "");
            if (calendar.HasValue) text += " · theo lịch: " + ViMetric(calendar.Value, DayPlaces) + "/ngày trong " + Data.CalendarDays.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " ngày theo dõi"
                + (Data.CalendarHoursPerDay.HasValue ? ", máy bật ~" + Data.CalendarHoursPerDay.Value.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " giờ/ngày" : "");
            else text += Data.Since.HasValue ? " · trung bình theo lịch có sau 1 ngày theo dõi (từ " + Data.Since.Value.ToString("dd/MM/yyyy") + ")" : "";
            return text;
        }
        public string WritePerDayDetail { get { return PerDayDetail(Data == null ? null : Data.Written, Data == null ? null : Data.CalendarWritePerDay); } }
        public string ReadPerDayDetail { get { return PerDayDetail(Data == null ? null : Data.Read, Data == null ? null : Data.CalendarReadPerDay); } }
        public string WrittenDetail { get { return Detail(Data == null ? null : Data.Written); } }
        public string ReadDetail { get { return Detail(Data == null ? null : Data.Read); } }
        public string Size { get { return Data != null && Data.Capacity.HasValue ? ViMetric(Data.Capacity.Value, Places) : "—"; } }
        public string SizeDetail { get { return Data != null && Data.Capacity.HasValue ? "= " + Other(Data.Capacity.Value) + " · " + Vi(Data.Capacity.Value) + " byte" + (Data.CapacitySource == "Windows disk size" ? " · theo Windows" : "") : ""; } }

        static FactItem Fact(string label, string value, string note = null, Brush tone = null) { return new FactItem { Label = label, Value = value, Note = note, Tone = tone ?? TextInk }; }
        public FactItem[] Facts {
            get {
                if (Data == null) return new FactItem[0];
                var list = new List<FactItem>();
                Action<string, string> add = (label, value) => { if (!string.IsNullOrWhiteSpace(value)) list.Add(Fact(label, value)); };
                add("Mẫu ổ", Data.Model ?? Name); add("Dòng sản phẩm", Data.Family ?? (Data.DetectedProfile == null ? null : Data.DetectedProfile + " (nhận diện tự động)")); add("Số sê-ri", Data.Serial); add("Firmware", Data.Firmware);
                add("Loại", Data.Kind); add("Kích thước", Data.FormFactor); add("Giao tiếp", Data.Interface); add("Kết nối (Windows)", Data.Bus);
                add("Giao thức SMART", Join(" · ", Data.Protocol, Data.Transport == null ? null : "-d " + Data.Transport)); add("Chế độ đọc", Data.ModeUsed);
                add("Kích thước sector", Data.SectorSize); add("TRIM", Data.Trim); add("Chuẩn ATA", Data.Standard); add("Số ổ (Windows)", Number.ToString());
                return list.ToArray();
            }
        }
        public FactItem[] Health {
            get {
                if (!Ready) return new FactItem[0];
                var list = new List<FactItem>();
                list.Add(Fact("SMART tổng thể", Data.Health == "true" ? "Đạt" : Data.Health == "false" ? "KHÔNG ĐẠT" : "Không rõ",
                    Data.AttributeOnly ? "Suy ra từ ngưỡng thuộc tính (box không chuyển lệnh trạng thái)" : null, Data.Health == "false" ? BadInk : Data.Health == "true" ? GoodInk : InfoInk));
                foreach (var c in Data.Counters.Where(c => !c.En.StartsWith("Average")))   // averages have their own tiles
                    list.Add(Fact(c.Vi, c.Text ?? (c.Value.HasValue ? Vi(c.Value.Value) + (c.Suffix ?? "") : "—"), c.Note, c.Level >= 3 ? BadInk : c.Level == 2 ? WarnInk : TextInk));
                return list.ToArray();
            }
        }
        public Visibility HealthEmpty { get { return Ready && Data.Counters.Count == 0 ? Visibility.Visible : Visibility.Collapsed; } }
        public VolumeItem[] Volumes {
            get {
                if (Data == null) return new VolumeItem[0];
                return Data.Volumes.Select(v => {
                    var used = v.Total - v.Free;
                    double percent = v.Total.IsZero ? 0 : (double)(used * 1000 / v.Total) / 10.0;
                    string name = v.Path.Length == 3 ? v.Path.TrimEnd('\\') + (string.IsNullOrEmpty(v.Label) ? "" : "  " + v.Label) : "Phân vùng không có ký tự ổ";
                    return new VolumeItem {
                        Name = name, Path = v.Path, Kind = Join(" · ", v.FileSystem, percent.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + "% đã dùng"), Percent = percent,
                        Tone = percent >= 95 ? BadInk : percent >= 85 ? WarnInk : BusyInk,
                        Usage = ViMetric(used, Places) + " / " + ViMetric(v.Total, Places) + "  ·  trống " + ViMetric(v.Free, Places)
                    };
                }).ToArray();
            }
        }
        public string VolumeNote { get { return Data == null ? "" : Data.Volumes.Count == 0 ? "Không có phân vùng đã gắn mà Windows truy cập được." : "Dung lượng đang chiếm của hệ thống tệp, khác với tổng dữ liệu đã ghi suốt đời ổ."; } }
        public string AttributeTitle { get { return Ready && Data.IsNvme ? "NVMe SMART/Health log (0x02)" : "Thuộc tính SMART" + (Ready && Data.Attributes.Count == 0 ? " · thiết bị không cung cấp" : ""); } }
        public List<AttributeRow> Attributes { get { return Data == null ? new List<AttributeRow>() : Data.Attributes; } }
        public string Report { get { return Data == null ? "Đang chờ đọc…" : Data.Text; } }
        public string CalibrationText = "";
        public string CalibrationInfo { get { return CalibrationText; } }
    }

    static DriveItem[] Inventory() {
        var list = new List<DriveItem>();
        using (var query = new ManagementObjectSearcher("SELECT Index,Model,PNPDeviceID,SerialNumber FROM Win32_DiskDrive"))
        using (var drives = query.Get())
            foreach (ManagementBaseObject item in drives) {
                if (item["Index"] == null) continue;
                list.Add(new DriveItem { Number = Convert.ToUInt32(item["Index"], CultureInfo.InvariantCulture), Name = (string)item["Model"], Identity = item["PNPDeviceID"] + "\n" + item["SerialNumber"] });
            }
        return list.OrderBy(item => item.Number).ToArray();
    }
    // Keep an existing item (and its data) only if the same physical device still has the same disk number.
    static DriveItem[] Reconcile(DriveItem[] previous, DriveItem[] found) {
        return found.Select(disk => previous.FirstOrDefault(old => old.Number == disk.Number && old.Identity == disk.Identity && old.Name == disk.Name) ?? disk).ToArray();
    }
    static Snapshot SafeProbe(uint number, string mode) {
        Snapshot snap;
        try { snap = Probe(number, mode); }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) { snap = new Snapshot { Number = number, Mode = mode, ModeUsed = mode, Failed = true, Error = error.Message }; }
        snap.Time = DateTime.Now;
        var writer = new StringWriter();
        Print(snap, writer, true);
        snap.Text = writer.ToString();
        return snap;
    }

    static int Dashboard(bool admin) {
        DriveItem.Admin = admin;
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (sender, evt) => { evt.Handled = true; MessageBox.Show(evt.Exception.Message, "SSDCheck", MessageBoxButton.OK, MessageBoxImage.Warning); };
        var assembly = Assembly.GetExecutingAssembly();
        Window window;
        using (var input = assembly.GetManifestResourceStream("Dashboard.xaml")) window = (Window)XamlReader.Load(input);
        using (var input = assembly.GetManifestResourceStream("ssdcheck.ico")) {
            var frames = new IconBitmapDecoder(input, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
            window.Icon = frames.OrderByDescending(item => item.PixelWidth).First();
            ((Image)window.FindName("Mark")).Source = frames.OrderBy(item => Math.Abs(item.PixelWidth - 64)).First();
        }
        Func<string, object> find = name => window.FindName(name);
        var nav = (ListBox)find("Nav"); var overviewItem = (ListBoxItem)find("OverviewItem"); var list = (ListBox)find("Drives");
        var units = (ListBox)find("Units"); var refresh = (Button)find("Refresh"); var export = (Button)find("Export");
        var cards = (ItemsControl)find("Cards"); var summary = (TextBlock)find("Summary"); var count = (TextBlock)find("DriveCount");
        var overview = (ScrollViewer)find("OverviewPanel"); var detail = (ScrollViewer)find("DetailPanel");
        var status = (TextBlock)find("Status"); var clock = (TextBlock)find("Clock"); var route = (ComboBox)find("Route");
        var chip = (Border)find("AdminChip"); var chipText = (TextBlock)find("AdminText");
        chip.Background = admin ? GoodBack : WarnBack; chipText.Foreground = admin ? GoodInk : WarnInk;
        chipText.Text = admin ? "Quyền quản trị" : "Quyền thường";
        if (!admin) ((Border)find("AccessNote")).Visibility = Visibility.Visible;
        ((Button)find("Elevate")).Click += (sender, evt) => { if (TryElevate()) window.Close(); };

        var disks = new DriveItem[0]; bool busy = false, closing = false, switching = false;
        units.ItemsSource = new[] { "TB", "GB", "MB", "TiB", "GiB" }; units.SelectedItem = "GB";
        route.ItemsSource = Modes;
        Func<int> places = () => new[] { 12, 9, 6, -40, -30 }[Math.Max(0, units.SelectedIndex)];

        Action showSummary = () => {
            count.Text = disks.Length.ToString();
            if (disks.Length == 0) { summary.Text = "Không tìm thấy ổ vật lý. Ứng dụng tiếp tục theo dõi khi cắm thêm ổ."; return; }
            var parts = new List<string> { disks.Length + " ổ đĩa" };
            var groups = new[] { "tốt", "chưa đủ dữ liệu", "cần kiểm tra", "nguy hiểm" };
            for (int level = 3; level >= 0; level--) { int n = disks.Count(d => d.Data != null && d.Level == level); if (n > 0) parts.Add(n + " " + groups[level]); }
            int waiting = disks.Count(d => d.Data == null); if (waiting > 0) parts.Add(waiting + " đang đọc");
            summary.Text = string.Join("  ·  ", parts) + "   —   nhấp vào thẻ để xem chi tiết.";
        };
        Action view = () => {
            var selected = list.SelectedItem as DriveItem;
            overview.Visibility = selected == null ? Visibility.Visible : Visibility.Collapsed;
            detail.Visibility = selected == null ? Visibility.Collapsed : Visibility.Visible;
            detail.DataContext = selected;
            if (selected != null) { switching = true; route.SelectedItem = selected.Mode; switching = false; detail.ScrollToTop(); }
        };
        nav.SelectionChanged += (sender, evt) => { if (switching || nav.SelectedItem == null) return; switching = true; list.SelectedItem = null; switching = false; view(); };
        list.SelectionChanged += (sender, evt) => {
            if (switching) return;
            switching = true; if (list.SelectedItem != null) nav.SelectedItem = null; else nav.SelectedItem = overviewItem; switching = false; view();
        };
        cards.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((sender, evt) => {
            var source = evt.OriginalSource as FrameworkElement;
            var item = source == null ? null : source.DataContext as DriveItem;
            if (item != null) list.SelectedItem = item;
        }));
        units.SelectionChanged += (sender, evt) => { foreach (var disk in disks) { disk.Places = places(); disk.Update(); } };

        Action<DriveItem[]> sync = found => {
            var next = Reconcile(disks, found);
            if (next.SequenceEqual(disks)) return;
            var selected = list.SelectedItem as DriveItem;
            disks = next;
            foreach (var disk in disks) disk.Places = places();
            switching = true;
            list.ItemsSource = disks; cards.ItemsSource = disks;
            list.SelectedItem = disks.Contains(selected) ? selected : null;
            if (list.SelectedItem == null) nav.SelectedItem = overviewItem;
            switching = false;
            view(); showSummary();
        };
        Func<Task> scan = null;
        scan = async () => {
            if (busy || closing) return;
            busy = true;
            try {
                DriveItem[] found;
                try { found = await Task.Run(() => Inventory()); }
                catch (Exception error) { status.Text = "Không liệt kê được ổ đĩa qua WMI: " + error.Message; return; }
                if (closing) return;
                sync(found);
                while (!closing) {
                    var disk = disks.FirstOrDefault(d => d.Data == null || d.Pending || DateTime.Now - d.Data.Time >= TimeSpan.FromMinutes(5));
                    if (disk == null) break;
                    int epoch = disk.Epoch; string mode = disk.Mode; uint number = disk.Number;
                    status.Text = "Đang đọc SMART ổ " + number + " · " + disk.Title + "…";
                    var result = await Task.Run(() => SafeProbe(number, mode));
                    if (closing || result == null) break;
                    DriveItem[] after = null;
                    try { after = await Task.Run(() => Inventory()); } catch (Exception) { }
                    if (after != null) sync(after);
                    if (disks.Contains(disk) && disk.Epoch == epoch) { disk.Data = result; disk.Pending = false; disk.Update(); }
                    showSummary();
                }
                var alerts = disks.Where(d => d.Level >= 2).OrderByDescending(d => d.Level).Select(d => d.Number.ToString()).ToArray();
                status.Text = alerts.Length != 0 ? "Cảnh báo: kiểm tra ổ " + string.Join(", ", alerts) + " — xem lý do và hướng xử lý trong thẻ của ổ."
                    : disks.Length == 0 ? "Không tìm thấy ổ vật lý · đang theo dõi kết nối."
                    : "Sẵn sàng · tự phát hiện cắm/rút · SMART tự làm mới mỗi 5 phút.";
                clock.Text = "Cập nhật " + DateTime.Now.ToString("HH:mm:ss");
            } finally { busy = false; }
        };
        route.SelectionChanged += async (sender, evt) => {
            var disk = list.SelectedItem as DriveItem; var mode = route.SelectedItem as string;
            if (switching || disk == null || mode == null || mode == disk.Mode) return;
            disk.Mode = mode; disk.Epoch++; disk.Data = null; disk.Update(); showSummary();
            await scan();
        };
        Func<Task> refreshAll = async () => { foreach (var disk in disks) { disk.Pending = true; disk.Epoch++; } await scan(); };
        refresh.Click += async (sender, evt) => await refreshAll();
        window.KeyDown += async (sender, evt) => { if (evt.Key == Key.F5) await refreshAll(); };
        // The attribute table is laid out at full height; forward wheel scrolling to the page instead of the grid.
        ((DataGrid)find("AttrGrid")).PreviewMouseWheel += (sender, evt) => {
            evt.Handled = true;
            detail.ScrollToVerticalOffset(detail.VerticalOffset - evt.Delta / 3.0);
        };
        var calibrate = (Button)find("Calibrate");
        calibrate.Click += async (sender, evt) => {
            var disk = list.SelectedItem as DriveItem;
            if (disk == null || disk.Data == null || disk.Data.Failed) { MessageBox.Show(window, "Chưa đọc được SMART của ổ này.", "SSDCheck"); return; }
            if (!admin) { MessageBox.Show(window, "Cần quyền quản trị để đọc trực tiếp ổ đĩa.", "SSDCheck"); return; }
            if (busy) { MessageBox.Show(window, "Đang đọc SMART, thử lại sau vài giây.", "SSDCheck"); return; }
            busy = true; calibrate.IsEnabled = false; var snap = disk.Data;
            disk.CalibrationText = "Đang đọc thử 1 GiB trực tiếp từ ổ (chỉ đọc)…"; disk.Update(); status.Text = "Kiểm chứng bộ đếm ổ " + disk.Number + "…";
            try {
                var c = await Task.Run(() => Calibrate(snap, 1024));
                var lines = new List<string> { "Đã đọc " + Vi(c.Bytes) + " B (" + ViMetric(c.Bytes, -30) + ") trực tiếp, không ghi gì lên ổ · " + c.Time.ToString("HH:mm:ss") };
                if (c.StdDelta.HasValue && c.StdUnit.HasValue) {
                    var counted = c.StdDelta.Value * c.StdUnit.Value;
                    double ratio = (double)counted / (double)c.Bytes * 100;
                    lines.Add("Bộ đếm chuẩn tăng " + Vi(c.StdDelta.Value) + " × " + Vi(c.StdUnit.Value) + " B = " + Vi(counted) + " B → " + ratio.ToString("0.00", CultureInfo.InvariantCulture).Replace('.', ',') + "% lượng đã đọc" +
                        (ratio >= 99 && ratio <= 104 ? " (khớp; phần dư là truy cập nền của Windows)." : " — lệch, có thể do truy cập nền lớn; thử lại khi máy rảnh."));
                } else lines.Add("Ổ không có bộ đếm đọc chuẩn.");
                if (c.VendorDelta.HasValue) lines.Add("Thuộc tính hãng 242 “" + c.VendorName + "” tăng " + Vi(c.VendorDelta.Value) + (c.VendorUnit.HasValue ? " → đơn vị thực = " + Unit(c.VendorUnit.Value) + " (đã lưu; dùng cho 241/242 khi ổ thiếu bộ đếm chuẩn)." : " → không xác định được đơn vị chắc chắn."));
                disk.CalibrationText = string.Join("\n", lines);
                disk.Pending = true;
            } catch (Exception error) { disk.CalibrationText = "Không kiểm chứng được: " + error.Message; }
            finally { busy = false; calibrate.IsEnabled = true; disk.Update(); }
            await scan();
        };
        export.Click += (sender, evt) => {
            var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Văn bản (*.txt)|*.txt", FileName = "SSDCheck-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".txt", AddExtension = true };
            if (dialog.ShowDialog(window) != true) return;
            var text = new StringBuilder();
            text.AppendLine("SSDCheck report · " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " · smartctl 7.5 · " + (admin ? "administrator" : "standard user"));
            text.AppendLine("Serial numbers are included; remove them before sharing publicly.");
            text.AppendLine();
            foreach (var disk in disks) { text.AppendLine(new string('=', 78)); text.AppendLine(disk.Data == null ? "Disk " + disk.Number + ": not read yet" : disk.Data.Text); }
            try { File.WriteAllText(dialog.FileName, text.ToString(), new UTF8Encoding(true)); status.Text = "Đã lưu báo cáo: " + dialog.FileName; }
            catch (Exception error) { MessageBox.Show(window, "Không lưu được báo cáo: " + error.Message, "SSDCheck", MessageBoxButton.OK, MessageBoxImage.Warning); }
        };

        // Plug and play: WM_DEVICECHANGE (debounced) plus a periodic inventory check for missed notifications.
        var poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        poll.Tick += async (sender, evt) => await scan();
        var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        settle.Tick += async (sender, evt) => { settle.Stop(); await scan(); };
        window.SourceInitialized += (sender, evt) => HwndSource.FromHwnd(new WindowInteropHelper(window).Handle).AddHook(
            delegate (IntPtr hwnd, int message, IntPtr kind, IntPtr data, ref bool handled) {
                if (message == 0x0219) { settle.Stop(); settle.Start(); }
                return IntPtr.Zero;
            });
        window.ContentRendered += async (sender, evt) => { nav.SelectedItem = overviewItem; view(); poll.Start(); await scan(); };
        window.Closing += (sender, evt) => { closing = true; poll.Stop(); settle.Stop(); Abort(); };
        app.Run(window);
        return 0;
    }
}
