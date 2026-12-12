// SSDCheck core: reads SMART / health data through the bundled smartctl 7.5 (read-only commands),
// keeps only standard, verifiable sources for headline figures and builds a health assessment.
// C# 5 / .NET Framework 4.5+ (compiled with the csc.exe that ships with Windows).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

static partial class SsdCheck {
    const string Unknown = "not reported";
    static string folder;
    static readonly string[] Modes = "auto ata sat sat,12 sat,16 scsi nvme sntasmedia sntjmicron sntrealtek sntasmedia/sat sntjmicron/sat sntrealtek/sat".Split();
    static readonly object processLock = new object();
    static Process activeProcess;
    static volatile bool shuttingDown;

    // ---------- JSON helpers (smartctl --json is mapped to XML by the BCL JSON reader) ----------
    static XElement At(XElement root, params string[] path) { return path.Aggregate(root, (node, key) => node == null ? null : node.Element(key)); }
    static string Text(XElement root, params string[] path) { return (string)At(root, path); }
    static BigInteger? Number(string text) {
        BigInteger value;
        return text != null && BigInteger.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value) ? value : (BigInteger?)null;
    }
    static int? Int(XElement root, params string[] path) {
        int value;
        return int.TryParse(Text(root, path), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value) ? value : (int?)null;
    }
    static BigInteger? Count(XElement obj, string key) { return Number(Text(obj, key + "_s") ?? Text(obj, key)); }
    static string Show(BigInteger? value) { return value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : Unknown; }
    // Explicit comparisons: BigInteger has both long and ulong operators, so literals are ambiguous (CS0121).
    static bool Gt(BigInteger? value, long limit) { return value.HasValue && value.Value > limit; }
    static bool Ge(BigInteger? value, long limit) { return value.HasValue && value.Value >= limit; }
    static bool Is(BigInteger? value, long expected) { return value.HasValue && value.Value == expected; }
    static IEnumerable<XElement> Items(XElement array) { return array == null ? Enumerable.Empty<XElement>() : array.Elements(); }

    // ATA Device Statistics (ACS-3+): only entries flagged valid by the device are used.
    static BigInteger? Stat(XElement report, int page, int offset) {
        var values = (from entry in Items(At(report, "ata_device_statistics", "pages")) where Count(entry, "number") == page
                      from row in Items(entry.Element("table"))
                      where Count(row, "offset") == offset && Text(row, "flags", "valid") == "true"
                      select Count(row, "value")).Distinct().ToArray();
        return values.Length == 1 ? values[0] : null;
    }
    // Leading integer of the drivedb-formatted raw value of a named ATA attribute (name identifies meaning).
    static BigInteger? Attribute(XElement report, params string[] names) {
        foreach (var row in Items(At(report, "ata_smart_attributes", "table"))) {
            if (!names.Contains(Text(row, "name"))) continue;
            var match = Regex.Match(Text(row, "raw", "string") ?? "", @"^\s*(\d+)");
            if (match.Success) return Number(match.Groups[1].Value);
        }
        return null;
    }
    static string[] Messages(XElement report, string severity = null) {
        return Items(At(report, "smartctl", "messages")).Where(m => severity == null || Text(m, "severity") == severity).Select(m => Text(m, "string")).Where(m => m != null).ToArray();
    }

    // ---------- data model ----------
    public sealed class Reason {
        public int Level; public string Vi, En;
    }
    public sealed class Assessment {
        public int Level;
        public readonly List<Reason> Reasons = new List<Reason>();
        public readonly List<Reason> Notes = new List<Reason>();
        public string Message { get { return Reasons.Count == 0 ? "Không thấy dấu hiệu bất thường trong các chỉ số đọc được." : string.Join(" / ", Reasons.Select(r => r.Vi)); } }
        public string English { get { return Reasons.Count == 0 ? "No warning signs in the readable indicators." : string.Join(" / ", Reasons.Select(r => r.En)); } }
    }
    public sealed class Counter {
        public string En, Vi, Suffix, Note, EnText; public BigInteger? Value; public string Text; public int Level;
    }
    public sealed class AttributeRow {
        public string Id { get; set; } public string Name { get; set; } public string Value { get; set; } public string Worst { get; set; }
        public string Threshold { get; set; } public string Raw { get; set; } public string State { get; set; } public string Kind { get; set; } public int Level { get; set; }
    }
    public sealed class VolumeRow {
        public string Path, Label, FileSystem; public BigInteger Total, Free;
    }
    public sealed class Amount {
        public BigInteger Low, High, Units, UnitBytes;
        public string Source;
        public bool Vendor; public DateTime Calibrated;
        public BigInteger Wraps, StdRaw, VendorRaw, VendorUnit, Residual; public int VendorId;
        public BigInteger Step;   // > 0: the device only counts whole steps of this size (true value in [Low, Low + Step))
        public bool Unverified; public string VendorName;   // vendor attribute whose unit comes only from its drivedb name
        public string Format(int places) { var low = Metric(Low, places); var high = Metric(High, places); return low == high ? high : low + " .. " + high; }
        public string Raw { get { return (Low == High ? "" : Low + " .. ") + High + " B"; } }
        public override string ToString() { return Format(9) + " (" + Raw + "; " + Source + ")"; }
    }
    public sealed class Snapshot {
        public uint Number; public string Mode, ModeUsed, Error;
        public string Model, Family, Serial, Firmware, Protocol, Transport, Bus, FormFactor, Interface, Kind, SectorSize, Trim, Standard;
        public bool IsNvme, IsAta, IsRotational;
        public string Health; public bool AttributeOnly, Partial, Failed; public int Status;
        public BigInteger? Capacity, Hours, Cycles, Used;
        public string CapacitySource, WearSource, HoursSource, CyclesSource;
        public Amount Read, Written;
        public int? Temp, TempMax, TempMin, TempWarn, TempCrit;
        public Assessment Assessment;
        public readonly List<Counter> Counters = new List<Counter>();
        public readonly List<AttributeRow> Attributes = new List<AttributeRow>();
        public readonly List<VolumeRow> Volumes = new List<VolumeRow>();
        public string VolumeError;
        public BigInteger? VendorUnit;
        public BigInteger? WearLimit; public string WearIssue, WearIssueEn;            // wear indicator vs. host writes consistency
        public BigInteger? VendorUsed; public string VendorWearVi, VendorWearEn; public int VendorWearRank; // fallback wear from vendor attributes
        public BigInteger? AvgErase, MaxErase, MinErase, RatedErase;                   // NAND erase counts (named vendor attributes)
        public DateTime? Since; public BigInteger? SinceHours, SinceWritten, SinceUsed; // first locally recorded reading
        public BigInteger? MaxUsed;                                                    // highest wear indicator seen before this reading
        public DateTime? LastSeen; public BigInteger? SinceRead;                      // history: previous reading time, first read total
        public bool RateIssue; public string RejectedVendor;                          // counters vs. interface speed x power-on time
        public BigInteger? WritePerDay, ReadPerDay;                                    // per power-on day (24 power-on hours)
        public BigInteger? CalendarWritePerDay, CalendarReadPerDay; public double? CalendarHoursPerDay; public double CalendarDays; // since first reading
        public string Raw, Text;
        public DateTime Time;
        public bool HasData { get { return Health != null || Used.HasValue || Cycles.HasValue || Hours.HasValue || Temp.HasValue || Read != null || Written != null; } }
    }

    // ---------- health assessment ----------
    static readonly string[] NvmeWarningVi = { "dung lượng dự phòng dưới ngưỡng", "nhiệt độ vượt ngưỡng", "độ tin cậy NVM suy giảm", "phương tiện chuyển sang chỉ đọc", "bộ nhớ sao lưu khả biến lỗi", "vùng PMR chỉ đọc" };
    static readonly string[] NvmeWarningEn = { "spare below threshold", "temperature threshold", "NVM reliability degraded", "media read-only", "volatile memory backup failed", "PMR read-only" };
    static string Bits(int value, string[] names) {
        var parts = Enumerable.Range(0, names.Length).Where(bit => (value & (1 << bit)) != 0).Select(bit => names[bit]).ToList();
        if ((value & ~((1 << names.Length) - 1)) != 0) parts.Add("0x" + value.ToString("X2"));
        return string.Join(", ", parts);
    }
    static Assessment Assess(XElement report, int status, BigInteger? used, bool attributeOnly) {
        var result = new Assessment();
        Action<int, string, string> flag = (level, vi, en) => { result.Level = Math.Max(result.Level, level); result.Reasons.Add(new Reason { Level = level, Vi = vi, En = en }); };
        Action<string, string> note = (vi, en) => result.Notes.Add(new Reason { Vi = vi, En = en });
        string passed = Text(report, "smart_status", "passed");
        if (passed == "false" || (status & 8) != 0) flag(3, "SMART báo ổ đang hỏng (FAILING). Sao lưu ngay và thay ổ.", "SMART overall health: FAILING. Back up now and replace the drive.");
        else if ((status & 16) != 0) flag(3, "Có thuộc tính tiền hỏng (pre-fail) đang dưới ngưỡng. Sao lưu ngay và chuẩn bị thay ổ.", "Pre-failure attribute currently at/below threshold. Back up now and plan replacement.");
        var nvme = At(report, "nvme_smart_health_information_log");
        var warning = Count(nvme, "critical_warning");
        if (Gt(warning, 0)) {
            int bits = (int)(warning.Value & 255);
            int level = (bits & ~2) != 0 ? 3 : 2;
            flag(level, "NVMe Critical Warning 0x" + bits.ToString("X2") + ": " + Bits(bits, NvmeWarningVi) + ". " + (level == 3 ? "Sao lưu ngay." : "Kiểm tra tản nhiệt."),
                 "NVMe critical warning 0x" + bits.ToString("X2") + ": " + Bits(bits, NvmeWarningEn) + ".");
        }
        var spare = Count(nvme, "available_spare"); var threshold = Count(nvme, "available_spare_threshold");
        if (spare.HasValue && threshold.HasValue && threshold.Value.Sign > 0 && spare.Value < threshold.Value)
            flag(3, "Dung lượng dự phòng " + spare + "% dưới ngưỡng " + threshold + "% của nhà sản xuất. Sao lưu ngay và chuẩn bị thay ổ.", "Available spare " + spare + "% below threshold " + threshold + "%.");
        int? current = Int(report, "temperature", "current"), critical = Int(report, "temperature", "critical_limit_max"), operating = Int(report, "temperature", "op_limit_max");
        if (current.HasValue && critical > 0 && current >= critical) flag(3, "Nhiệt độ " + current + " °C đạt ngưỡng tới hạn " + critical + " °C của ổ. Giảm tải ngay, kiểm tra tản nhiệt.", "Temperature " + current + " C at critical limit " + critical + " C.");
        else if (current.HasValue && operating > 0 && current >= operating) flag(2, "Nhiệt độ " + current + " °C đạt giới hạn vận hành " + operating + " °C của ổ. Kiểm tra tản nhiệt, luồng gió.", "Temperature " + current + " C at operating limit " + operating + " C.");
        var errors = Count(nvme, "media_errors");
        if (Gt(errors, 0)) flag(2, "Có " + errors + " lỗi toàn vẹn dữ liệu (media errors) tích lũy. Kiểm tra bản sao lưu và theo dõi bộ đếm.", errors + " media/data integrity errors recorded.");
        var reallocated = Attribute(report, "Reallocated_Sector_Ct");
        if (Gt(reallocated, 0)) flag(2, "Có " + reallocated + " sector đã bị tái phân bổ (SMART 5). Sao lưu và theo dõi xem số này có tăng không.", reallocated + " reallocated sectors (attribute 5).");
        var pending = Attribute(report, "Current_Pending_Sector") ?? Stat(report, 3, 56);
        if (Gt(pending, 0)) flag(2, "Có " + pending + " sector đang chờ tái phân bổ (không đọc ổn định). Sao lưu ngay dữ liệu quan trọng.", pending + " pending/candidate sectors.");
        var offline = Attribute(report, "Offline_Uncorrectable");
        if (Gt(offline, 0)) flag(2, "Có " + offline + " sector lỗi không sửa được khi tự quét (SMART 198). Sao lưu và kiểm tra bề mặt ổ.", offline + " offline uncorrectable sectors (attribute 198).");
        var uncorrectable = Stat(report, 4, 8) ?? Attribute(report, "Reported_Uncorrect");
        if (Gt(uncorrectable, 0)) flag(2, "Ổ đã báo " + uncorrectable + " lỗi không sửa được cho máy chủ. Kiểm tra bản sao lưu.", uncorrectable + " reported uncorrectable errors.");
        if ((status & 32) != 0) flag(2, "Thuộc tính SMART từng chạm ngưỡng trong quá khứ. Xem bảng thuộc tính (cột Trạng thái).", "An attribute was at/below threshold in the past.");
        if ((status & 128) != 0) flag(2, "Nhật ký tự kiểm tra (self-test) có lần chạy báo lỗi. Sao lưu và chạy lại kiểm tra.", "Self-test log contains errors.");
        if ((status & 64) != 0) note("Nhật ký lỗi của ổ có bản ghi; lỗi cũ có thể do mất nguồn hay cáp, không nhất thiết là hỏng.", "Device error log contains records.");
        if (Ge(used, 100) && !Gt(used, 255)) flag(2, "Đã dùng hết độ bền định mức của nhà sản xuất (" + used + (Is(used, 255) ? "+" : "") + "%). Ổ chưa chắc hỏng, nhưng nên lên kế hoạch thay và sao lưu thường xuyên.", "Rated endurance exhausted (" + used + "%).");
        else if (Ge(used, 90) && !Ge(used, 100)) flag(2, "Độ bền còn lại ước tính ≤ 10%. Lên kế hoạch thay ổ và kiểm tra bản sao lưu.", "Estimated remaining endurance <= 10%.");
        if (passed == null) flag(1, "Không đọc được trạng thái SMART tổng thể; không thể kết luận ổ khỏe hay hỏng.", "Overall SMART status unavailable.");
        if (attributeOnly) note("Trạng thái SMART được suy ra từ kiểm tra ngưỡng thuộc tính (thiết bị/box không chuyển lệnh SMART RETURN STATUS).", "SMART status derived from an attribute threshold check.");
        if ((status & 4) != 0) note("Một số lệnh hoặc nhật ký SMART không được thiết bị/box trả về; các chỉ số hiển thị vẫn hợp lệ.", "Some SMART commands/logs failed or returned invalid data.");
        return result;
    }

    // ---------- units ----------
    static string Duration(BigInteger? hours) {
        return hours.HasValue ? hours + " h (" + hours / 24 + " d " + hours % 24 + " h)" : Unknown;
    }
    // Decimal SI conversion with 2 fractional digits, integer arithmetic, half up. places: 12 TB, 9 GB, 6 MB.
    static string Metric(BigInteger bytes, int places) {
        var scale = BigInteger.Pow(10, places - 2);
        var cents = (bytes + scale / 2) / scale;
        return (cents / 100).ToString(CultureInfo.InvariantCulture) + "." + (cents % 100).ToString("D2", CultureInfo.InvariantCulture) + (places == 12 ? " TB" : places == 9 ? " GB" : " MB");
    }
    static readonly NumberFormatInfo ViNumber = CreateViNumber();
    static NumberFormatInfo CreateViNumber() {
        var format = (NumberFormatInfo)CultureInfo.InvariantCulture.NumberFormat.Clone();
        format.NumberGroupSeparator = "."; format.NumberDecimalSeparator = ","; format.NumberGroupSizes = new[] { 3 };
        return format;
    }
    // Vietnamese presentation: 1.234,56 GB
    static string Vi(BigInteger value) { return value.ToString("N0", ViNumber); }
    // places: 12 / 9 / 6 = decimal TB / GB / MB; -40 / -30 / -20 = binary TiB / GiB / MiB (what Windows Explorer labels "GB").
    static string ViMetric(BigInteger bytes, int places) {
        BigInteger cents;
        if (places > 0) { var scale = BigInteger.Pow(10, places - 2); cents = (bytes + scale / 2) / scale; }
        else { var divisor = BigInteger.Pow(2, -places); cents = (bytes * 100 + divisor / 2) / divisor; }
        string unit = places == 12 ? " TB" : places == 9 ? " GB" : places == 6 ? " MB" : places == -40 ? " TiB" : places == -30 ? " GiB" : " MiB";
        return Vi(cents / 100) + "," + (cents % 100).ToString("D2", CultureInfo.InvariantCulture) + unit;
    }
    static string Capacity(BigInteger value) {
        return Metric(value, 9) + " (" + value + " B)";
    }
    // NVMe data units: thousands of 512-byte units, rounded up (NVMe base spec; Microsoft NVME_HEALTH_INFO_LOG).
    // ATA: valid Device Statistics page 1 logical sector counts x logical sector size.
    static Amount Traffic(BigInteger? units, BigInteger? sector, bool nvme) {
        if (!units.HasValue || !sector.HasValue || sector.Value.Sign <= 0 || (nvme && units.Value.IsZero)) return null;
        BigInteger high = units.Value * (nvme ? new BigInteger(512000) : sector.Value);
        return new Amount { Low = nvme ? high - 511488 : high, High = high, Units = units.Value, UnitBytes = nvme ? 512000 : sector.Value, Source = nvme ? units + " NVMe data units" : units + " logical sectors x " + sector + " B" };
    }

    // ---------- empirical counter calibration (read-only) ----------
    // Vendor attributes 241/242 have no standard unit and drivedb names are often wrong (measured here: TEAM and
    // Colorful "Total_LBAs_Read" count 32 MiB, SK hynix "Total_Reads_GB" counts 512 B sectors). Reading a known number
    // of bytes straight from the device and observing the counter increase measures the real unit.
    public sealed class Calibration {
        public BigInteger Bytes; public BigInteger? StdDelta, StdUnit, VendorDelta, VendorUnit; public string VendorName; public DateTime Time;
        public string Key;
    }
    static readonly long[] VendorUnits = { 512, 4096, 65536, 1048576, 33554432, 1000000000, 1073741824 };
    static XElement VendorCounter(XElement report, int id) {
        return Items(At(report, "ata_smart_attributes", "table")).FirstOrDefault(row => Text(row, "id") == id.ToString(CultureInfo.InvariantCulture)
            && Regex.IsMatch(Text(row, "name") ?? "", "(?i)(lba|read|writ|host|gib|gb|mib|32mib)"));
    }
    static BigInteger? VendorValue(XElement report, int id) {
        var row = VendorCounter(report, id);
        return row == null ? null : Number((Regex.Match(Text(row, "raw", "string") ?? "", @"^\s*(\d+)").Groups[1].Value));
    }
    static string CalibrationKey(Snapshot snap) { return (snap.Model + "|" + snap.Serial + "|" + snap.Firmware).Replace('\t', ' ').Replace('\n', ' '); }
    static string CalibrationFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SSDCheck", "calibration.tsv"); } }
    static BigInteger? StoredVendorUnit(Snapshot snap, out DateTime when) {
        when = DateTime.MinValue;
        try {
            if (!File.Exists(CalibrationFile)) return null;
            var key = CalibrationKey(snap);
            foreach (var line in File.ReadAllLines(CalibrationFile, Encoding.UTF8).Reverse()) {
                var cells = line.Split('\t');
                if (cells.Length >= 3 && cells[0] == key) {
                    DateTime.TryParse(cells[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when);
                    return Number(cells[1]);
                }
            }
        } catch (IOException) { } catch (UnauthorizedAccessException) { }
        return null;
    }
    static void StoreVendorUnit(Calibration c) {
        if (!c.VendorUnit.HasValue || c.Key == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(CalibrationFile));
        File.AppendAllText(CalibrationFile, c.Key + "\t" + c.VendorUnit + "\t" + c.Time.ToString("o", CultureInfo.InvariantCulture) + Environment.NewLine, Encoding.UTF8);
    }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(Microsoft.Win32.SafeHandles.SafeFileHandle file, IntPtr buffer, int count, out int read, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFilePointerEx(Microsoft.Win32.SafeHandles.SafeFileHandle file, long distance, out long position, uint method);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);
    // Sequential uncached read (GENERIC_READ only, FILE_FLAG_NO_BUFFERING, page-aligned buffer). Never writes.
    static long RawRead(uint disk, long offset, int mib) {
        const int chunk = 1 << 20;
        using (var handle = CreateFile(@"\\.\PhysicalDrive" + disk, 0x80000000, 3, IntPtr.Zero, 3, 0x20000000, IntPtr.Zero)) {
            if (handle.IsInvalid) throw new IOException("Cannot open the disk for reading (Windows error " + Marshal.GetLastWin32Error() + ").");
            long position;
            if (!SetFilePointerEx(handle, offset, out position, 0)) throw new IOException("Seek failed (Windows error " + Marshal.GetLastWin32Error() + ").");
            IntPtr buffer = VirtualAlloc(IntPtr.Zero, (UIntPtr)chunk, 0x3000, 0x04);
            if (buffer == IntPtr.Zero) throw new OutOfMemoryException();
            try {
                long total = 0;
                for (int i = 0; i < mib && !shuttingDown; i++) {
                    int got;
                    if (!ReadFile(handle, buffer, chunk, out got, IntPtr.Zero)) throw new IOException("Read failed (Windows error " + Marshal.GetLastWin32Error() + ").");
                    if (got <= 0) break;
                    total += got;
                }
                return total;
            } finally { VirtualFree(buffer, UIntPtr.Zero, 0x8000); }
        }
    }
    static Calibration Calibrate(Snapshot snap, int mib) {
        string device = "/dev/pd" + snap.Number;
        string mode = snap.ModeUsed.StartsWith("auto → ") ? snap.ModeUsed.Substring(7) : snap.ModeUsed;
        int status;
        var before = Read(device, mode, "-x", out status);
        if ((status & 3) != 0) throw new IOException("SMART unavailable before the test.");
        var nvmeBefore = At(before, "nvme_smart_health_information_log");
        BigInteger? std0 = nvmeBefore != null ? Count(nvmeBefore, "data_units_read") : Stat(before, 1, 40);
        BigInteger? vendor0 = VendorValue(before, 242);
        long capacity = snap.Capacity.HasValue && snap.Capacity.Value < long.MaxValue ? (long)snap.Capacity.Value : 0;
        long span = capacity / 2 - (long)mib * 1048576;
        long offset = span > 1073741824 ? (new Random().Next(1, (int)Math.Min(span / 1073741824, 1000)) * 1073741824L) : 0;
        long bytes = RawRead(snap.Number, offset, mib);
        System.Threading.Thread.Sleep(500);
        var after = Read(device, mode, "-x", out status);
        var nvmeAfter = At(after, "nvme_smart_health_information_log");
        BigInteger? std1 = nvmeAfter != null ? Count(nvmeAfter, "data_units_read") : Stat(after, 1, 40);
        BigInteger? vendor1 = VendorValue(after, 242);
        var result = new Calibration { Bytes = bytes, Time = DateTime.Now, Key = CalibrationKey(snap) };
        if (std0.HasValue && std1.HasValue) { result.StdDelta = std1 - std0; result.StdUnit = nvmeAfter != null ? 512000 : Count(after, "logical_block_size"); }
        if (vendor0.HasValue && vendor1.HasValue && vendor1 > vendor0) {
            result.VendorDelta = vendor1 - vendor0; result.VendorName = Text(VendorCounter(after, 242), "name");
            double measured = (double)bytes / (double)result.VendorDelta.Value;
            // Accept the nearest plausible unit only if the measurement is within 15 % and has enough resolution (>= 16 steps).
            var best = VendorUnits.OrderBy(u => Math.Abs(Math.Log(measured / u))).First();
            if (Ge(result.VendorDelta, 16) && Math.Abs(measured / best - 1) <= 0.15) result.VendorUnit = best;
        }
        if (result.VendorUnit.HasValue) StoreVendorUnit(result);
        return result;
    }
    static string Unit(BigInteger bytes) {
        return bytes == 33554432L ? "32 MiB" : bytes == 1073741824L ? "1 GiB" : bytes == 1048576L ? "1 MiB" : bytes == 65536L ? "64 KiB" : bytes == 1000000000L ? "1 GB" : Vi(bytes) + " B";
    }

    // ---------- smartctl process ----------
    // SSDCheck's own drive database additions (attribute meanings verified by measurement), searched before drivedb.h.
    const string LocalDb = "drivedb-ssdcheck.h";
    static void Extract(string name) {
        using (var source = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) {
            if (source == null) throw new FileNotFoundException("Missing embedded resource " + name);
            using (var dest = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None)) source.CopyTo(dest);
        }
    }
    static void Abort() {
        shuttingDown = true;
        lock (processLock) {
            if (activeProcess != null) try { activeProcess.Kill(); } catch (InvalidOperationException) { } catch (Win32Exception) { }
        }
    }
    static XElement Read(string device, string mode, string query, out int status) {
        if (shuttingDown) throw new OperationCanceledException();
        var start = new ProcessStartInfo(Path.Combine(folder, "smartctl.exe"), "--json=vo -B drivedb.h -B +" + LocalDb + " " + query + " -d " + mode + " " + device) {
            WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using (var process = Process.Start(start)) {
            lock (processLock) activeProcess = process;
            try {
                var output = process.StandardOutput.ReadToEndAsync();
                var errors = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60000)) {
                    try { process.Kill(); } catch (InvalidOperationException) { } catch (Win32Exception) { }
                    process.WaitForExit();
                    throw new TimeoutException("smartctl did not answer within 60 s (" + device + ", -d " + mode + ")");
                }
                process.WaitForExit();
                status = process.ExitCode;
                string text = output.GetAwaiter().GetResult(); errors.GetAwaiter().GetResult();
                if (shuttingDown) throw new OperationCanceledException();
                if (string.IsNullOrWhiteSpace(text)) throw new IOException("smartctl returned no data (exit status " + status + ")");
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                using (var reader = JsonReaderWriterFactory.CreateJsonReader(bytes, XmlDictionaryReaderQuotas.Max)) return XElement.Load(reader);
            } finally { lock (processLock) activeProcess = null; }
        }
    }

    // ---------- Windows inventory (MSFT_* on Windows 8+, Win32_* fallback on Windows 7) ----------
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetDiskFreeSpaceEx(string root, out ulong available, out ulong total, out ulong free);
    static readonly string[] BusTypes = "Unknown SCSI ATAPI ATA IEEE1394 SSA FibreChannel USB RAID iSCSI SAS SATA SD MMC Virtual FileBackedVirtual Spaces NVMe SCM UFS".Split();
    static BigInteger? WindowsDisk(uint disk, out string bus) {
        bus = null;
        try {
            using (var query = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT Size,BusType FROM MSFT_Disk WHERE Number=" + disk))
            using (var items = query.Get()) foreach (ManagementBaseObject item in items) {
                var index = Number(Convert.ToString(item["BusType"], CultureInfo.InvariantCulture));
                if (index.HasValue && index < BusTypes.Length) bus = BusTypes[(int)index.Value];
                return Number(Convert.ToString(item["Size"], CultureInfo.InvariantCulture));
            }
        } catch (ManagementException) { } catch (UnauthorizedAccessException) { } catch (COMException) { }
        try {
            using (var query = new ManagementObjectSearcher("SELECT Size,InterfaceType FROM Win32_DiskDrive WHERE Index=" + disk))
            using (var items = query.Get()) foreach (ManagementBaseObject item in items) {
                bus = bus ?? (string)item["InterfaceType"];
                return Number(Convert.ToString(item["Size"], CultureInfo.InvariantCulture));
            }
        } catch (ManagementException) { } catch (UnauthorizedAccessException) { } catch (COMException) { }
        return null;
    }
    static IEnumerable<string> AccessPaths(uint disk) {
        var paths = new List<string>();
        try {
            using (var query = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT AccessPaths FROM MSFT_Partition WHERE DiskNumber=" + disk))
            using (var partitions = query.Get()) foreach (ManagementBaseObject part in partitions) {
                var list = (string[])part["AccessPaths"] ?? new string[0];
                string path = list.FirstOrDefault(item => item.Length == 3 && item.EndsWith(@":\")) ?? list.FirstOrDefault(item => item.StartsWith(@"\\?\Volume"));
                if (path != null) paths.Add(path);
            }
            return paths;
        } catch (ManagementException) { } catch (UnauthorizedAccessException) { } catch (COMException) { }
        // Windows 7: Win32_DiskDrive -> Win32_DiskPartition -> Win32_LogicalDisk associations.
        try {
            using (var parts = new ManagementObjectSearcher("ASSOCIATORS OF {Win32_DiskDrive.DeviceID='\\\\.\\PHYSICALDRIVE" + disk + "'} WHERE AssocClass=Win32_DiskDriveToDiskPartition"))
            using (var partList = parts.Get()) foreach (ManagementBaseObject part in partList) {
                using (var logical = new ManagementObjectSearcher("ASSOCIATORS OF {Win32_DiskPartition.DeviceID='" + part["DeviceID"] + "'} WHERE AssocClass=Win32_LogicalDiskToPartition"))
                using (var logicalList = logical.Get()) foreach (ManagementBaseObject item in logicalList) paths.Add(item["DeviceID"] + @"\");
            }
        } catch (ManagementException) { } catch (UnauthorizedAccessException) { } catch (COMException) { }
        return paths;
    }
    static void Volumes(Snapshot snap) {
        foreach (var path in AccessPaths(snap.Number).Distinct()) {
            ulong available, total, free;
            if (!GetDiskFreeSpaceEx(path, out available, out total, out free) || free > total) continue;
            string label = null, fs = null;
            try { if (path.Length == 3) { var info = new DriveInfo(path); if (info.IsReady) { label = info.VolumeLabel; fs = info.DriveFormat; } } }
            catch (IOException) { } catch (ArgumentException) { } catch (UnauthorizedAccessException) { }
            snap.Volumes.Add(new VolumeRow { Path = path, Label = label, FileSystem = fs, Total = total, Free = free });
        }
        if (snap.Volumes.Count == 0) snap.VolumeError = "no accessible mounted filesystem";
    }

    // ---------- probing ----------
    static bool NeedsBridgeProbe(XElement report, int status) {
        if ((status & 3) != 0) return Messages(report).Any(m => m.IndexOf("USB bridge", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("specify device type", StringComparison.OrdinalIgnoreCase) >= 0);
        return Text(report, "device", "protocol") == "SCSI" && At(report, "smart_status") == null && At(report, "endurance_used") == null;
    }
    // "sat" is the standard SCSI/ATA Translation (rejected harmlessly by non-SAT bridges); vendor NVMe pass-through
    // modes are tried only after it and only for the matching USB vendor id reported by smartctl.
    static IEnumerable<string> BridgeCandidates(XElement report) {
        yield return "sat";
        var match = Messages(report).Select(m => Regex.Match(m, @"0x([0-9a-fA-F]{4}):0x[0-9a-fA-F]{4}")).FirstOrDefault(m => m.Success);
        string vid = match == null ? "" : match.Groups[1].Value.ToLowerInvariant();
        if (vid == "152d") yield return "sntjmicron";
        if (vid == "174c") yield return "sntasmedia";
        if (vid == "0bda") yield return "sntrealtek";
    }
    static Snapshot Probe(uint disk, string mode) {
        var snap = new Snapshot { Number = disk, Mode = mode, ModeUsed = mode, Time = DateTime.Now };
        string bus; var windowsSize = WindowsDisk(disk, out bus); snap.Bus = bus;
        string device = "/dev/pd" + disk;
        int status;
        var report = Read(device, mode, "-x", out status);
        if (mode == "auto" && string.Equals(bus, "USB", StringComparison.OrdinalIgnoreCase) && NeedsBridgeProbe(report, status)) {
            foreach (var candidate in BridgeCandidates(report)) {
                int next; XElement alternative;
                try { alternative = Read(device, candidate, "-x", out next); }
                catch (IOException) { continue; } catch (XmlException) { continue; } catch (TimeoutException) { continue; }
                if ((next & 3) == 0 && (At(alternative, "smart_status") != null || At(alternative, "nvme_smart_health_information_log") != null || At(alternative, "ata_smart_attributes") != null)) {
                    report = alternative; status = next; snap.ModeUsed = "auto → " + candidate; break;
                }
            }
        }
        snap.Status = status;
        var output = At(report, "smartctl", "output");
        snap.Raw = output == null ? null : string.Join(Environment.NewLine, output.Elements().Select(line => new string(line.Value.Where(ch => ch == '\t' || !char.IsControl(ch)).ToArray())));
        var nvme = At(report, "nvme_smart_health_information_log");
        snap.Protocol = Text(report, "device", "protocol"); snap.Transport = Text(report, "device", "type");
        snap.IsNvme = nvme != null || snap.Protocol == "NVMe"; snap.IsAta = snap.Protocol == "ATA";
        snap.Model = Text(report, "model_name") ?? Join(" ", Text(report, "scsi_vendor"), Text(report, "scsi_product")) ?? Text(report, "product");
        snap.Family = Text(report, "model_family"); snap.Serial = Text(report, "serial_number");
        snap.Firmware = Text(report, "firmware_version") ?? Text(report, "scsi_revision") ?? Text(report, "revision");
        var capSmart = Count(At(report, "user_capacity"), "bytes") ?? Count(report, "nvme_total_capacity");
        snap.Capacity = capSmart ?? windowsSize;
        snap.CapacitySource = capSmart.HasValue ? "smartctl user_capacity" : windowsSize.HasValue ? "Windows disk size" : null;
        if ((status & 3) != 0) {
            snap.Failed = true;
            var why = Messages(report).FirstOrDefault(m => m.IndexOf("open", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0 || m.IndexOf("bridge", StringComparison.OrdinalIgnoreCase) >= 0) ?? Messages(report).FirstOrDefault();
            snap.Error = (why ?? "smartctl exit status " + status).Trim();
            Volumes(snap);
            return snap;
        }
        // device description
        var rpm = Int(report, "rotation_rate");
        snap.IsRotational = rpm > 0;
        snap.Kind = snap.IsNvme ? "SSD · NVMe" : rpm == 0 ? "SSD" : rpm > 0 ? "HDD · " + rpm + " rpm" : null;
        snap.FormFactor = Text(report, "form_factor", "name");
        string sata = Text(report, "sata_version", "string"), now = Text(report, "interface_speed", "current", "string"), max = Text(report, "interface_speed", "max", "string");
        snap.Interface = snap.IsNvme ? (Text(report, "nvme_version", "string") == null ? "NVMe" : "NVMe " + Text(report, "nvme_version", "string"))
            : Join(" · ", sata, now == null ? null : now + (max != null && max != now ? " (tối đa " + max + ")" : ""));
        var logical = Count(report, "logical_block_size"); var physical = Count(report, "physical_block_size");
        snap.SectorSize = logical == null ? null : logical + " B" + (physical.HasValue && physical != logical ? " logic / " + physical + " B vật lý" : "");
        string trim = Text(report, "trim", "supported");
        snap.Trim = trim == "true" ? "Có" : trim == "false" ? "Không" : null;
        snap.Standard = Text(report, "ata_version", "string");
        // wear (standard sources only)
        BigInteger? used = snap.IsNvme ? Count(nvme, "percentage_used") : snap.IsAta ? Stat(report, 7, 8) : snap.Protocol == "SCSI" ? Count(At(report, "endurance_used"), "current_percent") : null;
        if (snap.IsAta && !used.HasValue && !snap.IsRotational) {
            try {
                int extra; string readMode = snap.ModeUsed.StartsWith("auto → ") ? snap.ModeUsed.Substring(7) : snap.ModeUsed;
                var page = Read(device, readMode, "-i -l devstat,7", out extra);
                if ((extra & 3) == 0 && snap.Serial != null && snap.Serial == Text(page, "serial_number") && snap.Model == Text(page, "model_name")) used = Stat(page, 7, 8);
            } catch (IOException) { } catch (XmlException) { } catch (TimeoutException) { }
        }
        bool validWear = used.HasValue && used.Value.Sign >= 0 && !Gt(used, 255);
        snap.Used = validWear ? used : null;
        snap.WearSource = !validWear ? null : snap.IsNvme ? "NVMe SMART/Health log 0x02 · Percentage Used" : snap.IsAta ? "ATA Device Statistics 7:8 · Percentage Used Endurance Indicator" : "SCSI Solid State Media log · Percentage Used Endurance";
        snap.Health = Text(report, "smart_status", "passed");
        snap.AttributeOnly = Messages(report).Any(m => m.IndexOf("based on an Attribute check", StringComparison.OrdinalIgnoreCase) >= 0);
        snap.Partial = snap.AttributeOnly || (status & 4) != 0;
        // usage counters
        snap.Hours = snap.IsNvme ? Count(nvme, "power_on_hours") : Stat(report, 1, 16) ?? Count(At(report, "power_on_time"), "hours");
        snap.HoursSource = !snap.Hours.HasValue ? null : snap.IsNvme ? "NVMe SMART/Health log" : Stat(report, 1, 16).HasValue ? "ATA Device Statistics 1:16" : "SMART power_on_time";
        snap.Cycles = snap.IsNvme ? Count(nvme, "power_cycles") : Stat(report, 1, 8) ?? Count(report, "power_cycle_count") ?? Count(At(report, "scsi_start_stop_cycle_counter"), "accumulated_start_stop_cycles");
        snap.CyclesSource = !snap.Cycles.HasValue ? null : snap.IsNvme ? "NVMe SMART/Health log" : Stat(report, 1, 8).HasValue ? "ATA Device Statistics 1:8" : "SMART power_cycle_count";
        snap.Read = Traffic(snap.IsNvme ? Count(nvme, "data_units_read") : Stat(report, 1, 40), snap.IsNvme ? 512 : logical, snap.IsNvme);
        snap.Written = Traffic(snap.IsNvme ? Count(nvme, "data_units_written") : Stat(report, 1, 24), snap.IsNvme ? 512 : logical, snap.IsNvme);
        if (snap.IsAta && (snap.Read == null || snap.Written == null)) {
            // 1) unit measured on this drive (Kiểm chứng bộ đếm), 2) unit stated by a curated drivedb attribute name, checked below
            DateTime when; var unit = StoredVendorUnit(snap, out when);
            if (unit.HasValue) {
                if (snap.Read == null) snap.Read = VendorAmount(VendorValue(report, 242), unit.Value, "242", when);
                if (snap.Written == null) snap.Written = VendorAmount(VendorValue(report, 241), unit.Value, "241", when);
            }
            if (snap.Read == null) snap.Read = NamedVendorAmount(report, false, logical ?? 512);
            if (snap.Written == null) snap.Written = NamedVendorAmount(report, true, logical ?? 512);
        }
        if (snap.Protocol == "SCSI" && !snap.IsNvme) {
            // SAS / SCSI (also USB disks that only answer SCSI): SPC error counter log parameter 5 "total bytes processed",
            // printed by smartctl as decimal gigabytes with 3 decimals, i.e. +/- 0.5 MB. 0 means not reported.
            if (snap.Read == null) snap.Read = ScsiAmount(report, "read");
            if (snap.Written == null) snap.Written = ScsiAmount(report, "write");
        }
        CheckRates(snap);
        snap.Temp = Int(report, "temperature", "current"); snap.TempMax = Int(report, "temperature", "lifetime_max"); snap.TempMin = Int(report, "temperature", "lifetime_min");
        snap.TempWarn = Int(report, "temperature", "op_limit_max"); snap.TempCrit = Int(report, "temperature", "critical_limit_max");
        if (snap.TempWarn <= 0) snap.TempWarn = null;
        if (snap.TempCrit <= 0) snap.TempCrit = null;
        snap.Assessment = Assess(report, status, snap.Used, snap.AttributeOnly);
        Counters(snap, report, nvme);
        VendorCrossCheck(snap, report);
        CheckRates(snap);   // again, on wrap-reconstructed totals
        History(snap);
        AttributeTable(snap, report, nvme);
        Volumes(snap);
        Usage(snap);   // after Volumes: the wear check compares the indicator with the occupied share of the drive
        VendorWear(snap, report);   // after Usage: replaces a missing or disproven standard indicator
        return snap;
    }
    // Vendor counter with an empirically measured unit; value N covers [N x unit, (N + 1) x unit) when the unit is coarse.
    static Amount VendorAmount(BigInteger? value, BigInteger unit, string id, DateTime when) {
        if (!value.HasValue) return null;
        var low = value.Value * unit;
        return new Amount { Low = low, High = unit > 512L ? low + unit - 1 : low, Units = value.Value, UnitBytes = unit, Vendor = true, Calibrated = when,
            Source = value + " x " + unit + " B (vendor attribute " + id + ", unit measured " + when.ToString("yyyy-MM-dd") + ")" };
    }
    // Unit stated by a drivedb attribute name (Host_Writes_32MiB, Lifetime_Writes_GiB, Total_LBAs_Written ...). Only names from a
    // drive-specific drivedb entry are used (model_family present): the generic default names of 241/242 carry no knowledge.
    // Names can still be wrong (SK hynix SC311 "Total_Writes_GB" counts sectors), so the result is marked unverified and must
    // pass the interface-rate check in CheckRates.
    static BigInteger? NamedUnit(string name, BigInteger sector) {
        if (Regex.IsMatch(name, "(?i)nand|flash|tlc|slc|mlc|page|erase|error|retry|fail|rate|count_?$")) return null;
        if (Regex.IsMatch(name, "(?i)32_?MiB")) return 33554432;
        if (Regex.IsMatch(name, "(?i)GiB")) return 1073741824;
        if (Regex.IsMatch(name, "(?i)MiB")) return 1048576;
        if (Regex.IsMatch(name, "(?i)(^|_)GB(_|$)")) return 1000000000;
        if (Regex.IsMatch(name, "(?i)LBAs?(_|$)|Sectors?(_|$)")) return sector;
        return null;
    }
    static Amount NamedVendorAmount(XElement report, bool write, BigInteger sector) {
        if (Text(report, "model_family") == null) return null;
        foreach (var row in Items(At(report, "ata_smart_attributes", "table"))) {
            string name = Text(row, "name") ?? "";
            if (!Regex.IsMatch(name, write ? "(?i)writ" : "(?i)read") || !Regex.IsMatch(name, "(?i)host|total|lifetime|lba")) continue;
            var unit = NamedUnit(name, sector);
            var raw = Number(Regex.Match(Text(row, "raw", "string") ?? "", @"^\s*(\d+)").Groups[1].Value);
            if (!unit.HasValue || !raw.HasValue || raw.Value.IsZero) continue;
            var low = raw.Value * unit.Value;
            return new Amount { Low = low, High = unit.Value > sector ? low + unit.Value - 1 : low, Units = raw.Value, UnitBytes = unit.Value, Vendor = true, Unverified = true,
                VendorId = Int(row, "id") ?? 0, VendorName = name,
                Source = raw + " x " + unit + " B (vendor attribute " + Text(row, "id") + " " + name + "; unit taken from the drivedb name, not verified)" };
        }
        return null;
    }
    static Amount ScsiAmount(XElement report, string page) {
        var text = Text(report, "scsi_error_counter_log", page, "gigabytes_processed");
        var match = Regex.Match(text ?? "", @"^\s*(\d+)\.(\d{3})\s*$");
        if (!match.Success) return null;
        var bytes = Number(match.Groups[1].Value + match.Groups[2].Value).Value * 1000000;   // xxx.yyy GB -> bytes (to 1 MB)
        if (bytes.IsZero) return null;
        return new Amount { Low = BigInteger.Max(0, bytes - 500000), High = bytes + 499999, Units = bytes / 1000000, UnitBytes = 1000000,
            Source = text + " GB (SCSI error counter log, total bytes processed, 3 decimals)" };
    }
    // Highest sustained host transfer rate the interface allows, in bytes per second (generous: SATA 600 MB/s,
    // SAS-4 2.4 GB/s, NVMe PCIe 5.0 x4 ~16 GB/s doubled). A counter implying more than this per power-on second is impossible:
    // either the counter unit or the power-on hours are wrong.
    static BigInteger MaxRate(Snapshot snap) { return snap.IsNvme ? 32000000000 : snap.IsAta ? 600000000 : 2400000000; }
    static void CheckRates(Snapshot snap) {
        if (!Gt(snap.Hours, 0)) return;
        var limit = snap.Hours.Value * 3600 * MaxRate(snap);
        for (int i = 0; i < 2; i++) {
            var amount = i == 0 ? snap.Written : snap.Read;
            if (amount == null || amount.Low <= limit) continue;
            if (amount.Unverified) {   // the drivedb unit is wrong: drop the figure rather than show it
                if (i == 0) snap.Written = null; else snap.Read = null;
                snap.RejectedVendor = Join(" · ", snap.RejectedVendor, (amount.VendorName ?? "attribute") + " = " + amount.Units + " × " + Unit(amount.UnitBytes));
            } else snap.RateIssue = true;   // standard counter is fine; the power-on hours are not (unit or reset)
        }
    }

    // ---------- 32-bit wrap detection (modular congruence) ----------
    // Some firmware stores the ACS Device Statistics sector counters in 32 bits, so they restart at 0 every 2^32 sectors
    // (2.2 TB at 512 B). Measured here: Colorful SL500 reports 1.00 TB written while attribute 241 x 32 MiB = 42.78 TB and
    // 42.78 TB mod 2^32 sectors equals the standard value within one 32 MiB step (read counter likewise, 15 wraps).
    // If vendor counter V with unit U satisfies V*U = (S + k*2^32) * sector, with |residual| < U, for BOTH 241 and 242,
    // then the unit U and the wrap count k are established from one snapshot: a chance match has probability ~2U/(2^32*sector)
    // per counter (about 1 in 32768 for 32 MiB units), i.e. about 1e-9 for both together.
    static readonly BigInteger Wrap32 = BigInteger.Pow(2, 32);
    static bool Congruent(BigInteger std, BigInteger sector, BigInteger vendor, BigInteger unit, out BigInteger wraps, out BigInteger residual) {
        var modulus = Wrap32 * sector;
        var d = vendor * unit - std * sector;
        wraps = d.Sign <= 0 ? BigInteger.Zero : (d + modulus / 2) / modulus;
        residual = d - wraps * modulus;
        return residual > -unit && residual <= unit;
    }
    public sealed class Congruence {
        public BigInteger Unit; public readonly BigInteger[] Wraps = new BigInteger[2], Residual = new BigInteger[2], Vendor = new BigInteger[2]; public readonly bool[] Has = new bool[2];
        public bool Both { get { return Has[0] && Has[1]; } }
    }
    static Congruence InferVendorUnit(Snapshot snap, XElement report) {
        if (!snap.IsAta) return null;
        var std = new[] { snap.Written, snap.Read }; var vendor = new[] { VendorValue(report, 241), VendorValue(report, 242) };
        var found = new List<Congruence>();
        foreach (var unit in VendorUnits) {
            var c = new Congruence { Unit = unit }; bool ok = true;
            for (int i = 0; i < 2; i++) {
                if (std[i] == null || std[i].Vendor || !vendor[i].HasValue || vendor[i].Value.IsZero) continue;
                BigInteger k, r;
                if (!Congruent(std[i].Units, std[i].UnitBytes, vendor[i].Value, unit, out k, out r)) { ok = false; break; }
                c.Wraps[i] = k; c.Residual[i] = r; c.Vendor[i] = vendor[i].Value; c.Has[i] = true;
            }
            if (ok && (c.Has[0] || c.Has[1])) found.Add(c);
        }
        return found.Count == 1 ? found[0] : null;   // ambiguous -> no conclusion
    }
    static void VendorCrossCheck(Snapshot snap, XElement report) {
        if (!snap.IsAta) return;
        var ids = new[] { 241, 242 };
        var vi = new[] { "Ghi theo thuộc tính 241 (hãng)", "Đọc theo thuộc tính 242 (hãng)" };
        var en = new[] { "Vendor attribute 241 bytes", "Vendor attribute 242 bytes" };
        var c = InferVendorUnit(snap, report);
        if (c != null) {
            snap.VendorUnit = c.Unit;
            bool wrapped = c.Both && (c.Wraps[0].Sign > 0 || c.Wraps[1].Sign > 0);
            // Both standard counters equal vendor x unit exactly, with a unit coarser than a sector: the firmware keeps one
            // coarse counter and the standard log is that counter x unit (seen on TEAM: low 16 bits of the sector count always 0).
            // The device then only knows the total to the step, so show [N x unit, (N + 1) x unit).
            bool stepped = c.Both && !wrapped && c.Residual[0].IsZero && c.Residual[1].IsZero && c.Vendor[0].Sign > 0 && c.Vendor[1].Sign > 0
                && c.Unit > snap.Written.UnitBytes && c.Unit > snap.Read.UnitBytes;
            if (stepped)
                foreach (var amount in new[] { snap.Written, snap.Read }) {
                    amount.Step = c.Unit; amount.High = amount.Low + c.Unit - 1;
                    amount.Source += "; device counts in " + c.Unit + " B steps (standard counter = vendor counter x step)";
                }
            for (int i = 0; i < 2; i++) {
                if (!c.Has[i]) continue;
                var std = i == 0 ? snap.Written : snap.Read;
                var vendorBytes = c.Vendor[i] * c.Unit;
                string note = Vi(c.Vendor[i]) + " × " + Unit(c.Unit) + " · ";
                if (c.Wraps[i].Sign > 0 && wrapped) {
                    var units = std.Units + c.Wraps[i] * Wrap32;
                    var fixedAmount = new Amount { Low = units * std.UnitBytes, High = units * std.UnitBytes, Units = units, UnitBytes = std.UnitBytes, Wraps = c.Wraps[i], StdRaw = std.Units,
                        VendorId = ids[i], VendorRaw = c.Vendor[i], VendorUnit = c.Unit, Residual = c.Residual[i],
                        Source = std.Units + " + " + c.Wraps[i] + " x 2^32 logical sectors x " + std.UnitBytes + " B (32-bit counter wrapped; confirmed by attribute " + ids[i] + " = " + c.Vendor[i] + " x " + c.Unit + " B)" };
                    if (i == 0) snap.Written = fixedAmount; else snap.Read = fixedAmount;
                    note += "bộ đếm chuẩn 32-bit đã quay vòng " + c.Wraps[i] + " lần; đã khôi phục";
                } else if (c.Wraps[i].Sign > 0) note += "gợi ý bộ đếm chuẩn đã quay vòng nhưng chỉ có một bộ đếm để xác minh — giữ bộ đếm chuẩn";
                else if (stepped) note += "trùng khớp tuyệt đối với bộ đếm chuẩn: ổ chỉ đếm theo bước " + Unit(c.Unit) + ", nên tổng thật nằm trong bước cuối";
                else note += "khớp bộ đếm chuẩn (lệch " + Vi(BigInteger.Abs(c.Residual[i])) + " B < 1 đơn vị)";
                snap.Counters.Add(new Counter { Vi = vi[i], En = en[i], Value = vendorBytes, EnText = vendorBytes + " B (" + c.Vendor[i] + " x " + c.Unit + " B; wraps " + c.Wraps[i] + ", residual " + c.Residual[i] + " B)",
                    Text = ViMetric(vendorBytes, 9), Note = note });
            }
            if (wrapped) snap.Assessment.Notes.Add(new Reason { Vi = "Bộ đếm lưu lượng chuẩn của ổ chỉ lưu 32 bit và đã quay vòng về 0; tổng đọc/ghi đã được khôi phục và xác minh bằng thuộc tính 241/242 (đồng dư 2³²).",
                En = "Standard traffic counters are 32-bit and wrapped; totals reconstructed and verified with attributes 241/242 (mod 2^32 congruence)." });
            DateTime stored; var known = StoredVendorUnit(snap, out stored);
            if (c.Both && (!known.HasValue || known.Value != c.Unit)) {
                try { StoreVendorUnit(new Calibration { VendorUnit = c.Unit, Key = CalibrationKey(snap), Time = DateTime.Now }); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return;
        }
        DateTime when; var unitStored = StoredVendorUnit(snap, out when);
        if (!unitStored.HasValue) return;
        for (int i = 0; i < 2; i++) {
            var std = i == 0 ? snap.Written : snap.Read;
            var raw = VendorValue(report, ids[i]);
            if (!raw.HasValue || std == null || std.Vendor) continue;
            var amount = VendorAmount(raw, unitStored.Value, ids[i].ToString(CultureInfo.InvariantCulture), when);
            snap.Counters.Add(new Counter { Vi = vi[i], En = en[i], Value = amount.Low, EnText = amount.Low + " .. " + amount.High + " B (" + raw + " x " + unitStored + " B)",
                Text = ViMetric(amount.Low, 9) + " – " + ViMetric(amount.High, 9), Note = Vi(raw.Value) + " × " + Unit(unitStored.Value) + " (đo " + when.ToString("dd/MM/yyyy") + ") · không khớp đồng dư với bộ đếm chuẩn — dùng bộ đếm chuẩn" });
        }
    }
    // ---------- local history (first and latest reading per drive) ----------
    // Lets a later reading check whether the counters move together (a wear indicator driven by writes must rise with the data
    // written since the first reading) and gives calendar-day averages, which the drive itself cannot know.
    // File columns: kind (F first / L latest) \t key \t time \t hours \t written \t used \t max used \t read
    static readonly object HistoryLock = new object();
    static string HistoryFile { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SSDCheck", "history.tsv"); } }
    static string Cell(BigInteger? value) { return value.HasValue ? value.Value.ToString(CultureInfo.InvariantCulture) : ""; }
    static BigInteger? CellAt(string[] cells, int index) { return cells.Length > index ? Number(cells[index]) : null; }
    static void History(Snapshot snap) {
        if (snap.Serial == null || snap.Written == null || snap.Written.Unverified || !snap.Hours.HasValue) return;
        var key = CalibrationKey(snap);
        var readLow = snap.Read == null || snap.Read.Unverified ? (BigInteger?)null : snap.Read.Low;
        lock (HistoryLock) {
            try {
                var lines = File.Exists(HistoryFile) ? File.ReadAllLines(HistoryFile, Encoding.UTF8).ToList() : new List<string>();
                var first = lines.Select(l => l.Split('\t')).FirstOrDefault(c => c.Length >= 6 && c[0] == "F" && c[1] == key);
                var last = lines.Select(l => l.Split('\t')).LastOrDefault(c => c.Length >= 6 && c[0] == "L" && c[1] == key);
                BigInteger? maxUsed = null;
                foreach (var v in new[] { first == null ? null : CellAt(first, 5), last == null ? null : CellAt(last, 5), last == null ? null : CellAt(last, 6) })
                    if (v.HasValue && (!maxUsed.HasValue || v.Value > maxUsed.Value)) maxUsed = v;
                if (first != null) {
                    DateTime when; BigInteger? hours = CellAt(first, 3), written = CellAt(first, 4), read = CellAt(first, 7);
                    // a counter that went backwards means a different device state (reset, firmware change): start over
                    if (DateTime.TryParse(first[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when) && hours.HasValue && written.HasValue
                        && hours.Value <= snap.Hours.Value && written.Value <= snap.Written.Low && (!read.HasValue || !readLow.HasValue || read.Value <= readLow.Value)) {
                        snap.Since = when; snap.SinceHours = hours; snap.SinceWritten = written; snap.SinceUsed = CellAt(first, 5); snap.MaxUsed = maxUsed;
                        snap.SinceRead = read;
                        DateTime seen;
                        if (last != null && DateTime.TryParse(last[2], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out seen)) snap.LastSeen = seen;
                    } else { first = null; maxUsed = null; }
                }
                var stamp = string.Join("\t", key, DateTime.Now.ToString("o", CultureInfo.InvariantCulture), Cell(snap.Hours), Cell(snap.Written.Low), Cell(snap.Used));
                lines.RemoveAll(l => { var c = l.Split('\t'); return c.Length < 2 || (c[1] == key && (first == null || c[0] == "L")); });
                if (first == null) lines.Add("F\t" + stamp + "\t\t" + Cell(readLow));
                var highest = !snap.Used.HasValue ? maxUsed : !maxUsed.HasValue ? snap.Used : BigInteger.Max(maxUsed.Value, snap.Used.Value);
                lines.Add("L\t" + stamp + "\t" + Cell(highest) + "\t" + Cell(readLow));
                Directory.CreateDirectory(Path.GetDirectoryName(HistoryFile));
                File.WriteAllLines(HistoryFile, lines, Encoding.UTF8);
            } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    static string Ratio(BigInteger numerator, BigInteger denominator) {   // "1,78" (2 decimals, half up)
        if (denominator.Sign <= 0) return "—";
        var cents = (numerator * 200 + denominator) / (denominator * 2);
        return Vi(cents / 100) + "," + (cents % 100).ToString("D2", CultureInfo.InvariantCulture);
    }
    // ---------- usage figures and wear plausibility ----------
    // Percentage used is the firmware's own estimate (ACS-4 7:8, NVMe Percentage Used). Physically, wearing NAND needs NAND
    // writes, and NAND writes <= write amplification x host writes. With generous bounds (amplification 20, rated endurance only
    // 200 P/E cycles, raw NAND >= user capacity) the highest wear the recorded host writes can cause is
    // 100 x host x 20 / (200 x capacity) % = 10 x (drive writes) %. A higher indicator cannot come from these writes.
    const int MaxAmplification = 20, MinCycles = 200;
    static BigInteger Mid(Amount amount) { return (amount.Low + amount.High) / 2; }
    static void Usage(Snapshot snap) {
        Action<string, string> note = (textVi, textEn) => snap.Assessment.Notes.Add(new Reason { Vi = textVi, En = textEn });
        if (snap.RejectedVendor != null)
            note("Bỏ qua thuộc tính hãng " + snap.RejectedVendor + ": theo đơn vị trong tên (drivedb), lượng dữ liệu vượt tốc độ tối đa của giao tiếp trong toàn bộ thời gian bật máy, nên đơn vị đó sai. Dùng “Kiểm chứng bộ đếm” để đo đơn vị thật.",
                 "Vendor attribute ignored (" + Ascii(snap.RejectedVendor) + "): its drivedb unit implies more data than the interface can move in the power-on time.");
        if (snap.RateIssue)
            note("Số giờ bật máy của ổ (" + Vi(snap.Hours.Value) + " giờ) quá nhỏ so với lượng dữ liệu: tốc độ trung bình vượt giới hạn giao tiếp. Bộ đếm giờ của ổ có thể sai đơn vị hoặc đã bị đặt lại, nên không tính trung bình mỗi ngày bật máy.",
                 "Power-on hours too small for the traffic counters (average rate above the interface limit); per-day averages not computed.");
        // per power-on day: the drive's own clock (24 power-on hours), independent of how many hours a day the computer runs
        if (Gt(snap.Hours, 0) && !snap.RateIssue) {
            var hours = snap.Hours.Value;
            string basis = "Tổng " + "{0}" + " ÷ " + Ratio(hours, 24) + " ngày bật máy (" + Vi(hours) + " giờ ổ có điện)" + (hours < 168 ? " · ổ mới chạy ít giờ, trung bình chưa ổn định" : "");
            if (snap.Written != null) {
                snap.WritePerDay = Mid(snap.Written) * 24 / hours;
                snap.Counters.Add(new Counter { Vi = "Ghi trung bình / ngày bật máy", En = "Average written per power-on day", Value = snap.WritePerDay, Text = ViMetric(snap.WritePerDay.Value, 9),
                    EnText = Metric(snap.WritePerDay.Value, 9), Note = string.Format(basis, "ghi") });
            }
            if (snap.Read != null) {
                snap.ReadPerDay = Mid(snap.Read) * 24 / hours;
                snap.Counters.Add(new Counter { Vi = "Đọc trung bình / ngày bật máy", En = "Average read per power-on day", Value = snap.ReadPerDay, Text = ViMetric(snap.ReadPerDay.Value, 9),
                    EnText = Metric(snap.ReadPerDay.Value, 9), Note = string.Format(basis, "đọc") });
            }
        }
        // per calendar day: only this computer can know the calendar, so it comes from the local history (>= 1 day of it)
        if (snap.Since.HasValue) {
            snap.CalendarDays = (DateTime.Now - snap.Since.Value).TotalDays;
            if (snap.CalendarDays >= 1) {
                var scale = new BigInteger(Math.Round(snap.CalendarDays * 1000));
                if (snap.Written != null && snap.SinceWritten.HasValue) snap.CalendarWritePerDay = (snap.Written.Low - snap.SinceWritten.Value) * 1000 / scale;
                if (snap.Read != null && snap.SinceRead.HasValue) snap.CalendarReadPerDay = (snap.Read.Low - snap.SinceRead.Value) * 1000 / scale;
                if (snap.SinceHours.HasValue) snap.CalendarHoursPerDay = (double)(snap.Hours.Value - snap.SinceHours.Value) / snap.CalendarDays;
                var parts = new List<string>();
                if (snap.CalendarWritePerDay.HasValue) parts.Add("ghi " + ViMetric(snap.CalendarWritePerDay.Value, 9));
                if (snap.CalendarReadPerDay.HasValue) parts.Add("đọc " + ViMetric(snap.CalendarReadPerDay.Value, 9));
                if (snap.CalendarHoursPerDay.HasValue) parts.Add("bật " + snap.CalendarHoursPerDay.Value.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " giờ");
                snap.Counters.Add(new Counter { Vi = "Trung bình mỗi ngày theo lịch", En = "Average per calendar day", Text = string.Join(" · ", parts) + " / ngày",
                    EnText = Ascii(string.Join("; ", parts)) + " per day over " + snap.CalendarDays.ToString("0.0", CultureInfo.InvariantCulture) + " days",
                    Note = "Từ lần đọc đầu tiên trên máy này " + snap.Since.Value.ToString("dd/MM/yyyy") + " (" + snap.CalendarDays.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',') + " ngày)" });
            }
        }
        if (snap.Written == null || !snap.Capacity.HasValue || snap.Capacity.Value.Sign <= 0) return;
        var host = snap.Written.High; var capacity = snap.Capacity.Value;
        string fills = Ratio(host, capacity), fillsEn = fills.Replace(".", "").Replace(',', '.');
        snap.Counters.Add(new Counter { Vi = "Tổng ghi so với dung lượng", En = "Drive writes (host written / capacity)", Text = fills + " lần dung lượng ổ", EnText = fillsEn + " x capacity",
            Note = "Tổng dữ liệu máy đã ghi ÷ dung lượng ổ" });
        if (snap.Since.HasValue && snap.SinceWritten.HasValue) {
            var more = snap.Written.Low - snap.SinceWritten.Value;
            string delta = snap.Used.HasValue && snap.SinceUsed.HasValue ? (snap.Used.Value >= snap.SinceUsed.Value ? "+" : "") + (snap.Used.Value - snap.SinceUsed.Value) + "%" : null;
            snap.Counters.Add(new Counter { Vi = "Theo dõi từ " + snap.Since.Value.ToString("dd/MM/yyyy HH:mm"), En = "Since first reading " + snap.Since.Value.ToString("yyyy-MM-dd HH:mm"),
                Text = "ghi thêm " + ViMetric(more, 9) + (snap.SinceRead.HasValue && snap.Read != null ? " · đọc thêm " + ViMetric(snap.Read.Low - snap.SinceRead.Value, 9) : "")
                    + (delta == null ? "" : " · hao mòn " + delta) + " · " + Vi(snap.Hours.Value - snap.SinceHours.Value) + " giờ hoạt động",
                EnText = "written +" + Metric(more, 9) + (delta == null ? "" : "; wear " + delta) + "; +" + (snap.Hours.Value - snap.SinceHours.Value) + " h",
                Note = "So với lần đọc đầu tiên trên máy này (lưu trong %LOCALAPPDATA%\\SSDCheck\\history.tsv)" });
        }
        if (!snap.Used.HasValue || snap.IsRotational) return;
        var used = snap.Used.Value;
        var limit = (host * 100 * MaxAmplification + capacity * MinCycles - 1) / (capacity * MinCycles);
        bool tooHigh = used > limit + 5;
        // Real wear never decreases; an indicator lower than one already seen on this drive is not a wear counter.
        bool fell = snap.MaxUsed.HasValue && used < snap.MaxUsed.Value;
        if (!tooHigh && !fell) return;
        if (tooHigh) snap.WearLimit = limit;
        string vi = "Ô “Percentage Used” firmware báo " + used + "% KHÔNG phải hao mòn thật: ", en = "Wear indicator " + used + "% is not real wear:";
        var proofs = new List<string>(); bool occupancyMatch = false;
        if (tooHigh) {
            proofs.Add("ổ mới nhận " + ViMetric(host, 9) + " (" + fills + " lần dung lượng); kể cả khi khuếch đại ghi 20 lần và NAND chỉ chịu 200 chu kỳ, lượng ghi này chỉ gây hao mòn tối đa ~" + limit + "%");
            en += " inconsistent with host writes " + Metric(host, 9) + " (" + fillsEn + " x capacity), physical maximum ~" + limit + "%;";
        }
        if (fell) {
            proofs.Add("chỉ số đã GIẢM từ " + snap.MaxUsed + "% xuống " + used + "% (hao mòn thật không thể giảm)");
            en += " it decreased from " + snap.MaxUsed + "% to " + used + "%;";
        }
        // Firmware seen here (TEAM T253256GB / HT3C09B7) puts the share of capacity holding data into 7:8: writing 10 GiB raised it
        // 62 -> 65 and deleting + TRIM brought it back to 62. Compare with the filesystem usage of the drive's volumes.
        if (snap.Volumes.Count > 0) {
            var occupied = snap.Volumes.Aggregate(BigInteger.Zero, (sum, v) => sum + (v.Total - v.Free));
            var occupancy = occupied * 10000 / capacity;   // hundredths of a percent
            if (BigInteger.Abs(occupancy - used * 100) <= 250) {
                occupancyMatch = true;
                proofs.Add("con số trùng với tỉ lệ dung lượng đang chứa dữ liệu (" + Vi(occupancy / 100) + "," + (occupancy % 100).ToString("D2", CultureInfo.InvariantCulture) + "%), tức firmware ghi mức chiếm dụng vào ô này");
                en += " it matches the occupied share of the capacity (" + occupancy / 100 + "." + (occupancy % 100).ToString("D2", CultureInfo.InvariantCulture) + "%);";
            }
        }
        vi += string.Join("; ", proofs) + ". Không dùng con số này làm độ bền còn lại; ổ không cung cấp chỉ số hao mòn chuẩn đáng tin.";
        en = en.TrimEnd(';') + ". Remaining endurance unknown.";
        if (tooHigh && !fell && !occupancyMatch && snap.Since.HasValue && snap.SinceWritten.HasValue && snap.SinceUsed.HasValue) {
            var more = snap.Written.Low - snap.SinceWritten.Value;
            var expected = used * more / BigInteger.Max(host, 1);
            var rose = used - snap.SinceUsed.Value;
            if (Ge(expected, 3) && rose * 2 >= expected) {
                // the indicator does follow writes after all: report it, keep the note but say so
                vi += " Tuy nhiên từ " + snap.Since.Value.ToString("dd/MM/yyyy") + " chỉ số đã tăng " + rose + "% sau khi ghi thêm " + ViMetric(more, 9) + ", tương ứng lượng ghi — có thể là thật, hãy theo dõi.";
                en += " However it rose " + rose + "% after +" + Metric(more, 9) + " written.";
            }
        }
        snap.WearIssue = vi; snap.WearIssueEn = en;
        // endurance warnings derived from this indicator are void as well
        snap.Assessment.Reasons.RemoveAll(r => r.En.StartsWith("Rated endurance exhausted") || r.En.StartsWith("Estimated remaining endurance"));
        snap.Assessment.Level = snap.Assessment.Reasons.Count == 0 ? 0 : snap.Assessment.Reasons.Max(r => r.Level);
        snap.Assessment.Notes.Add(new Reason { Vi = vi, En = en });
    }
    // ---------- vendor wear (headline only when the standard indicator is missing or disproven) ----------
    // Attribute meaning comes from its name in a drive-specific database entry (drivedb.h or drivedb-ssdcheck.h); ranks:
    // 1 = explicit percentage, or average erase count / rated erase count; 2 = explicit normalized life names;
    // 3 = smartctl default names (177 Wear_Leveling_Count, 233 Media_Wearout_Indicator) whose normalized value most vendors,
    // and smartctl itself, use as remaining life. Every candidate must also respect the physical bound of Usage().
    static readonly string[] RawRemainingNames = { "Remaining_Lifetime_Perc", "Lifetime_Remaining%", "DriveLife_Remaining%", "Drive_Life_Remaining%", "Percent_Life_Remaining", "SSD_Life_Left_Perc" };
    static readonly string[] RawUsedNames = { "Percent_Lifetime_Used", "Perc_Rated_Life_Used", "Drive_Life_Used%", "DriveLife_Used%" };
    static readonly string[] NormalizedLifeNames = { "Percent_Lifetime_Remain", "Perc_Rated_Life_Remain", "SSD_Life_Left" };
    static readonly string[] DefaultLifeNames = { "Wear_Leveling_Count", "Media_Wearout_Indicator" };
    static readonly string[] AverageEraseNames = { "Average_Erase_Count", "Ave_Block-Erase_Count", "Average_Block-Erase_Ct", "Average_PE_Cycles_TLC", "Average_PE_Count" };
    static readonly string[] MaxEraseNames = { "Max_Erase_Count", "Maximum_Erase_Count", "Maximum_PE_Cycles_TLC" };
    static readonly string[] MinEraseNames = { "Min_Erase_Count", "Minimum_PE_Cycles_TLC" };
    static readonly string[] RatedEraseNames = { "Max_Erase_Count_of_Spec", "Max_Rated_PE_Count", "Rated_Erase_Count" };
    static XElement NamedRow(XElement report, string[] names) {
        return Items(At(report, "ata_smart_attributes", "table")).FirstOrDefault(row => names.Contains(Text(row, "name")));
    }
    static BigInteger? RawLead(XElement row) {
        if (row == null) return null;
        var match = Regex.Match(Text(row, "raw", "string") ?? "", @"^\s*(\d+)");
        return match.Success ? Number(match.Groups[1].Value) : null;
    }
    static string Label(XElement row) { return Text(row, "id") + " " + Text(row, "name"); }
    // Highest wear (%) the recorded host writes can physically cause; null when unknown. See Usage().
    static BigInteger? WearCeiling(Snapshot snap) {
        if (snap.Written == null || !snap.Capacity.HasValue || snap.Capacity.Value.Sign <= 0) return null;
        var capacity = snap.Capacity.Value;
        return (snap.Written.High * 100 * MaxAmplification + capacity * MinCycles - 1) / (capacity * MinCycles);
    }
    sealed class WearCandidate { public int Rank; public BigInteger Used; public string Vi, En; }
    static void VendorWear(Snapshot snap, XElement report) {
        if (!snap.IsAta || snap.IsRotational || Text(report, "model_family") == null) return;
        XElement avgRow = NamedRow(report, AverageEraseNames), maxRow = NamedRow(report, MaxEraseNames), minRow = NamedRow(report, MinEraseNames), ratedRow = NamedRow(report, RatedEraseNames);
        snap.AvgErase = RawLead(avgRow); snap.MaxErase = RawLead(maxRow); snap.MinErase = RawLead(minRow); snap.RatedErase = RawLead(ratedRow);
        if (snap.RatedErase.HasValue && snap.RatedErase.Value.IsZero) snap.RatedErase = null;   // 0 = not reported
        if (snap.AvgErase.HasValue) {
            var parts = new List<string> { "trung bình " + Vi(snap.AvgErase.Value) };
            if (snap.MaxErase.HasValue) parts.Add("cao nhất " + Vi(snap.MaxErase.Value));
            if (snap.MinErase.HasValue) parts.Add("thấp nhất " + Vi(snap.MinErase.Value));
            if (snap.RatedErase.HasValue) parts.Add("định mức " + Vi(snap.RatedErase.Value));
            snap.Counters.Add(new Counter { Vi = "Số lần xóa NAND mỗi khối", En = "NAND erase count per block", Value = snap.AvgErase, Text = string.Join(" · ", parts) + " lần",
                EnText = "average " + snap.AvgErase + (snap.MaxErase.HasValue ? ", max " + snap.MaxErase : "") + (snap.MinErase.HasValue ? ", min " + snap.MinErase : "") + (snap.RatedErase.HasValue ? ", rated " + snap.RatedErase : "") + " (attribute " + Label(avgRow) + ")",
                Note = "Thuộc tính " + Label(avgRow) + ". Mỗi lần xóa là một chu kỳ ghi lại khối NAND; NAND TLC thường chịu khoảng 3.000, QLC khoảng 1.000 chu kỳ" });
        }
        var list = new List<WearCandidate>();
        if (snap.AvgErase.HasValue && snap.RatedErase.HasValue)
            list.Add(new WearCandidate { Rank = 1, Used = snap.AvgErase.Value * 100 / snap.RatedErase.Value,
                Vi = "số lần xóa trung bình " + Vi(snap.AvgErase.Value) + " / định mức " + Vi(snap.RatedErase.Value) + " chu kỳ (thuộc tính " + Label(avgRow) + ", " + Label(ratedRow) + ")",
                En = "average erase count " + snap.AvgErase + " / rated " + snap.RatedErase + " (attributes " + Label(avgRow) + ", " + Label(ratedRow) + ")" });
        var row = NamedRow(report, RawRemainingNames); var raw = RawLead(row);
        if (raw.HasValue && raw.Value <= 100)
            list.Add(new WearCandidate { Rank = 1, Used = 100 - raw.Value, Vi = "thuộc tính " + Label(row) + " = " + raw + "% còn lại", En = "attribute " + Label(row) + " = " + raw + "% remaining" });
        row = NamedRow(report, RawUsedNames); raw = RawLead(row);
        if (raw.HasValue && raw.Value <= 255)
            list.Add(new WearCandidate { Rank = 1, Used = raw.Value, Vi = "thuộc tính " + Label(row) + " = " + raw + "% đã dùng", En = "attribute " + Label(row) + " = " + raw + "% used" });
        foreach (var names in new[] { NormalizedLifeNames, DefaultLifeNames }) {
            row = NamedRow(report, names); var value = row == null ? null : Int(row, "value");
            if (value.HasValue && value.Value >= 1 && value.Value <= 100)
                list.Add(new WearCandidate { Rank = names == NormalizedLifeNames ? 2 : 3, Used = 100 - value.Value,
                    Vi = "giá trị chuẩn hóa của thuộc tính " + Label(row) + " = " + value + (names == DefaultLifeNames ? " (tên mặc định, độ tin cậy thấp)" : ""),
                    En = "normalized value of attribute " + Label(row) + " = " + value });
        }
        if (list.Count == 0) return;
        var ceiling = WearCeiling(snap);
        var usable = list.Where(c => !ceiling.HasValue || c.Used <= ceiling.Value + 5).OrderBy(c => c.Rank).ToList();
        Action<string, string> note = (textVi, textEn) => snap.Assessment.Notes.Add(new Reason { Vi = textVi, En = textEn });
        bool standardMissing = !snap.Used.HasValue || snap.WearIssue != null;
        if (!standardMissing) {
            var check = usable.FirstOrDefault(c => c.Rank == 1);
            if (check != null && BigInteger.Abs(check.Used - snap.Used.Value) > 25)
                note("Chỉ số hao mòn chuẩn (" + snap.Used + "%) khác xa chỉ số của hãng (" + check.Used + "% theo " + check.Vi + "). Một trong hai không đúng; hãy theo dõi xem chỉ số nào tăng theo lượng ghi.",
                     "Standard wear " + snap.Used + "% differs from vendor " + check.Used + "% (" + check.En + ").");
            return;
        }
        if (usable.Count == 0) {
            note("Các thuộc tính hãng về tuổi thọ (" + string.Join("; ", list.Select(c => c.Vi)) + ") vượt mức hao mòn mà lượng ghi có thể gây ra, nên không dùng.",
                 "Vendor life attributes exceed the physical wear bound; not used.");
            return;
        }
        var best = usable[0];
        snap.VendorUsed = best.Used; snap.VendorWearVi = best.Vi; snap.VendorWearEn = best.En; snap.VendorWearRank = best.Rank;
        var disproof = snap.WearIssue == null ? null : snap.Assessment.Notes.FirstOrDefault(n => n.Vi == snap.WearIssue);
        if (disproof != null) {
            disproof.Vi = disproof.Vi.Replace("ổ không cung cấp chỉ số hao mòn chuẩn đáng tin.", "độ bền hiển thị lấy từ thuộc tính hãng: " + best.Vi + ".");
            disproof.En = disproof.En.Replace("Remaining endurance unknown.", "Using vendor estimate: " + best.En + ".");
        }
        var agree = usable.Skip(1).Where(c => c.Rank <= 2 && BigInteger.Abs(c.Used - best.Used) <= 10).Select(c => c.Vi).ToList();
        if (agree.Count > 0) snap.VendorWearVi += "; khớp với " + string.Join("; ", agree);
        if (snap.AvgErase.HasValue && !snap.RatedErase.HasValue)   // even the weakest NAND (QLC) is rated about 1000 cycles
            snap.VendorWearVi += "; đối chiếu: trung bình " + Vi(snap.AvgErase.Value) + " lần xóa/khối → hao mòn ≤ " + Ratio(snap.AvgErase.Value * 100, 1000) + "%";
        if (Ge(snap.VendorUsed, 100)) { snap.Assessment.Reasons.Add(new Reason { Level = 2, Vi = "Theo thuộc tính hãng, ổ đã dùng hết độ bền định mức (" + snap.VendorUsed + "%). Lên kế hoạch thay và sao lưu thường xuyên.", En = "Vendor attribute: rated endurance exhausted." }); }
        else if (Ge(snap.VendorUsed, 90)) { snap.Assessment.Reasons.Add(new Reason { Level = 2, Vi = "Theo thuộc tính hãng, độ bền còn lại ≤ 10%. Lên kế hoạch thay ổ.", En = "Vendor attribute: remaining endurance <= 10%." }); }
        snap.Assessment.Level = snap.Assessment.Reasons.Count == 0 ? 0 : snap.Assessment.Reasons.Max(r => r.Level);
    }
    static string Join(string separator, params string[] parts) {
        var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToArray();
        return list.Length == 0 ? null : string.Join(separator, list);
    }
    static void Add(Snapshot snap, string en, string vi, BigInteger? value, int alertAbove = -1, string suffix = null, string note = null) {
        if (!value.HasValue) return;
        snap.Counters.Add(new Counter { En = en, Vi = vi, Value = value, Suffix = suffix, Note = note, Level = alertAbove >= 0 && Gt(value, alertAbove) ? 2 : 0 });
    }
    static void Counters(Snapshot snap, XElement report, XElement nvme) {
        if (nvme != null) {
            var warning = Count(nvme, "critical_warning");
            if (warning.HasValue) {
                int bits = (int)(warning.Value & 255);
                snap.Counters.Add(new Counter { En = "Critical warning", Vi = "Cảnh báo nghiêm trọng", Value = warning, Text = bits == 0 ? "Không" : "0x" + bits.ToString("X2") + " · " + Bits(bits, NvmeWarningVi), Level = bits == 0 ? 0 : (bits & ~2) != 0 ? 3 : 2 });
            }
            var spare = Count(nvme, "available_spare"); var threshold = Count(nvme, "available_spare_threshold");
            if (spare.HasValue) snap.Counters.Add(new Counter { En = "Available spare %", Vi = "Dự phòng khả dụng", Value = spare, Text = spare + "%" + (threshold.HasValue ? " (ngưỡng " + threshold + "%)" : ""), Level = Gt(threshold, 0) && spare.Value < threshold.Value ? 3 : 0 });
            Add(snap, "Media errors", "Lỗi toàn vẹn dữ liệu", Count(nvme, "media_errors"), 0);
            Add(snap, "Error log entries", "Mục nhật ký lỗi", Count(nvme, "num_err_log_entries"), -1, null, "Thường gồm cả lỗi lệnh vô hại từ hệ điều hành");
            Add(snap, "Unsafe shutdowns", "Tắt nguồn đột ngột", Count(nvme, "unsafe_shutdowns"));
            Add(snap, "Warning temperature time (min)", "Thời gian vượt nhiệt cảnh báo", Count(nvme, "warning_temp_time"), 0, " phút");
            Add(snap, "Critical temperature time (min)", "Thời gian vượt nhiệt tới hạn", Count(nvme, "critical_comp_time"), 0, " phút");
            Add(snap, "Controller busy time (min)", "Thời gian bộ điều khiển bận", Count(nvme, "controller_busy_time"), -1, " phút");
            Add(snap, "Host read commands", "Số lệnh đọc", Count(nvme, "host_reads"));
            Add(snap, "Host write commands", "Số lệnh ghi", Count(nvme, "host_writes"));
            return;
        }
        if (snap.IsAta) {
            Add(snap, "Reallocated sectors", "Sector đã tái phân bổ", Attribute(report, "Reallocated_Sector_Ct"), 0);
            Add(snap, "Pending sectors", "Sector chờ tái phân bổ", Attribute(report, "Current_Pending_Sector") ?? Stat(report, 3, 56), 0);
            Add(snap, "Offline uncorrectable", "Lỗi không sửa được (quét)", Attribute(report, "Offline_Uncorrectable"), 0);
            Add(snap, "Reported uncorrectable", "Lỗi không sửa được (báo máy)", Stat(report, 4, 8) ?? Attribute(report, "Reported_Uncorrect"), 0);
            Add(snap, "Interface CRC errors", "Lỗi CRC giao tiếp", Stat(report, 6, 24) ?? Attribute(report, "UDMA_CRC_Error_Count"), -1, null, "Tăng do cáp/đầu nối/box, không phải lỗi bộ nhớ");
            Add(snap, "Unexpected power loss", "Mất nguồn đột ngột", Attribute(report, "Unexpect_Power_Loss_Ct", "Unsafe_Shutdown_Count"));
            Add(snap, "ATA error log entries", "Mục nhật ký lỗi ATA", Count(At(report, "ata_smart_error_log", "extended"), "count") ?? Count(At(report, "ata_smart_error_log", "summary"), "count"), -1, null, "Lỗi cũ có thể do mất nguồn hay cáp");
            var test = Items(At(report, "ata_smart_self_test_log", "extended", "table")).Concat(Items(At(report, "ata_smart_self_test_log", "standard", "table"))).FirstOrDefault();
            if (test != null) {
                string passed = Text(test, "status", "passed");
                snap.Counters.Add(new Counter { En = "Last self-test", Vi = "Tự kiểm tra gần nhất", Text = (Text(test, "type", "string") ?? "") + " · " + (passed == "true" ? "không lỗi" : passed == "false" ? "LỖI" : Text(test, "status", "string") ?? "?") + (Count(test, "lifetime_hours").HasValue ? " · lúc " + Vi(Count(test, "lifetime_hours").Value) + " giờ hoạt động" : ""),
                    EnText = (Text(test, "type", "string") ?? "") + "; " + (Text(test, "status", "string") ?? "?") + (Count(test, "lifetime_hours").HasValue ? "; at " + Count(test, "lifetime_hours") + " h" : ""), Level = passed == "false" ? 2 : 0 });
            }
            return;
        }
        Add(snap, "Grown defects", "Khuyết tật phát sinh", Count(report, "scsi_grown_defect_list"), 0);
        Add(snap, "Read uncorrected errors", "Lỗi đọc không sửa được", Count(At(report, "scsi_error_counter_log", "read"), "total_uncorrected_errors"), 0);
        Add(snap, "Write uncorrected errors", "Lỗi ghi không sửa được", Count(At(report, "scsi_error_counter_log", "write"), "total_uncorrected_errors"), 0);
    }
    static readonly Dictionary<string, string> NvmeLabels = new Dictionary<string, string> {
        {"critical_warning","Critical Warning"}, {"temperature","Composite Temperature (°C)"}, {"available_spare","Available Spare (%)"}, {"available_spare_threshold","Available Spare Threshold (%)"},
        {"percentage_used","Percentage Used (%)"}, {"data_units_read","Data Units Read (×512.000 B)"}, {"data_units_written","Data Units Written (×512.000 B)"}, {"host_reads","Host Read Commands"},
        {"host_writes","Host Write Commands"}, {"controller_busy_time","Controller Busy Time (phút)"}, {"power_cycles","Power Cycles"}, {"power_on_hours","Power On Hours"},
        {"unsafe_shutdowns","Unsafe Shutdowns"}, {"media_errors","Media and Data Integrity Errors"}, {"num_err_log_entries","Error Information Log Entries"},
        {"warning_temp_time","Warning Composite Temperature Time (phút)"}, {"critical_comp_time","Critical Composite Temperature Time (phút)"}
    };
    static void AttributeTable(Snapshot snap, XElement report, XElement nvme) {
        foreach (var row in Items(At(report, "ata_smart_attributes", "table"))) {
            string failed = Text(row, "when_failed") ?? "";
            int value = Int(row, "value") ?? -1, thresh = Int(row, "thresh") ?? 0;
            bool prefail = Text(row, "flags", "prefailure") == "true";
            snap.Attributes.Add(new AttributeRow {
                Id = Text(row, "id"), Name = (Text(row, "name") ?? "").Replace('_', ' '), Value = Text(row, "value"), Worst = Text(row, "worst"), Threshold = Text(row, "thresh"),
                Raw = Text(row, "raw", "string"),
                State = failed == "now" ? "Đang dưới ngưỡng" : failed == "past" ? "Từng dưới ngưỡng" : thresh > 0 && value >= 0 ? "Tốt" : "—",
                Kind = prefail ? "Quan trọng" : "Thông tin",
                Level = failed == "now" ? 3 : failed == "past" ? 2 : 0
            });
        }
        if (nvme != null) {
            foreach (var pair in NvmeLabels) {
                var value = Count(nvme, pair.Key);
                if (!value.HasValue) continue;
                snap.Attributes.Add(new AttributeRow { Id = "", Name = pair.Value, Raw = pair.Key == "critical_warning" ? "0x" + ((int)(value.Value & 255)).ToString("X2") : Vi(value.Value), State = "", Value = "", Worst = "", Threshold = "" });
            }
            int index = 1;
            foreach (var sensor in Items(At(nvme, "temperature_sensors")))
                snap.Attributes.Add(new AttributeRow { Id = "", Name = "Temperature Sensor " + index++ + " (°C)", Raw = sensor.Value, State = "", Value = "", Worst = "", Threshold = "" });
        }
    }

    // ---------- CLI ----------
    // CLI text stays ASCII so it reads correctly in any console code page or PowerShell pipe.
    static string Ascii(string text) {
        if (text == null) return null;
        var plain = new StringBuilder();
        foreach (char ch in text.Replace("·", "/").Replace("→", "->").Replace("–", "-").Replace("đ", "d").Replace("Đ", "D").Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) plain.Append(ch < 128 ? ch : '?');
        return plain.ToString().Normalize(NormalizationForm.FormC);
    }
    static void Print(Snapshot s, TextWriter output, bool full) {
        var writer = new StringWriter();
        WriteReport(s, writer, full);
        output.Write(output == Console.Out ? Ascii(writer.ToString()) : writer.ToString());
    }
    static void WriteReport(Snapshot s, TextWriter writer, bool full) {
        writer.WriteLine("Disk {0}: {1} | {2} | firmware {3}", s.Number, s.Model ?? Unknown, s.Protocol ?? Unknown, s.Firmware ?? Unknown);
        writer.WriteLine("Windows storage bus: {0}; read mode: {1}", s.Bus ?? Unknown, s.ModeUsed);
        writer.WriteLine("Device capacity: {0} [{1}]", s.Capacity.HasValue ? Capacity(s.Capacity.Value) : Unknown, s.CapacitySource ?? Unknown);
        if (s.Failed) {
            writer.WriteLine("SMART unavailable (smartctl status 0x{0:X2}): {1}", s.Status, s.Error);
            writer.WriteLine("Check disk number, administrator rights and USB bridge type.");
        } else {
            writer.WriteLine("SMART {0}{1}; endurance used: {2}; estimated remaining: {3}; smartctl status 0x{4:X2}",
                s.Health == "true" ? "PASS" : s.Health == "false" ? "FAIL" : "unknown", s.AttributeOnly ? " (attribute check only)" : "",
                s.Used.HasValue ? s.Used + (Is(s.Used, 255) ? "+%" : "%") + (s.WearIssue != null ? " (firmware value, NOT real wear - see note)" : "") : Unknown,
                s.Used.HasValue && s.WearIssue == null ? BigInteger.Max(0, 100 - s.Used.Value) + "%" : s.VendorUsed.HasValue ? BigInteger.Max(0, 100 - s.VendorUsed.Value) + "% (vendor attribute)" : Unknown, s.Status);
            if (s.VendorUsed.HasValue) writer.WriteLine("Vendor wear estimate: {0}% used, from {1}", s.VendorUsed, s.VendorWearEn);
            if ((s.Status & 4) != 0) writer.WriteLine("Partial report: at least one SMART command failed or returned invalid data. See --full.");
            writer.WriteLine("Device type: {0}; interface: {1}; serial: {2}", s.Kind ?? Unknown, s.Interface ?? Unknown, s.Serial ?? Unknown);
            writer.WriteLine("Power cycles: {0} (device counter, not OS boots)", Show(s.Cycles));
            writer.WriteLine("Power-on: {0}", Duration(s.Hours));
            writer.WriteLine("Host read: {0}", s.Read == null ? Unknown : s.Read.ToString());
            writer.WriteLine("Host written: {0}", s.Written == null ? Unknown : s.Written.ToString());
            writer.WriteLine("Temperature: {0}{1}", s.Temp.HasValue ? s.Temp + " C" : Unknown,
                (s.TempMax.HasValue ? "; lifetime max " + s.TempMax + " C" : "") + (s.TempWarn.HasValue ? "; operating limit " + s.TempWarn + " C" : "") + (s.TempCrit.HasValue ? "; critical limit " + s.TempCrit + " C" : ""));
            writer.WriteLine("Health assessment [{0}]: {1}", s.Assessment.Level, s.Assessment.English);
            foreach (var n in s.Assessment.Notes) writer.WriteLine("Note: {0}", n.En);
            writer.WriteLine("Transport: {0}; endurance source: {1}; power-on / cycles: {2} / {3}", s.Transport ?? Unknown, s.WearSource ?? Unknown, s.HoursSource ?? Unknown, s.CyclesSource ?? Unknown);
            foreach (var c in s.Counters) writer.WriteLine("  {0}: {1}", c.En, c.EnText ?? (c.Value.HasValue ? c.Value.Value.ToString(CultureInfo.InvariantCulture) : c.Text));
        }
        foreach (var v in s.Volumes) writer.WriteLine("Volume {0}: used {1}; free {2}; total {3} (filesystem)", v.Path, Capacity(v.Total - v.Free), Capacity(v.Free), Capacity(v.Total));
        if (s.Volumes.Count == 0) writer.WriteLine("Volume usage: unavailable ({0})", s.VolumeError ?? Unknown);
        if (full && s.Raw != null) { writer.WriteLine(); writer.WriteLine("--- smartctl -x (original report) ---"); writer.WriteLine(s.Raw); }
    }
    static int Disk(uint disk, string mode, bool full) {
        var snap = Probe(disk, mode);
        Print(snap, Console.Out, full);
        return snap.Failed || !snap.HasData ? 1 : 0;
    }

    // ---------- process entry ----------
    [DllImport("kernel32.dll")] static extern bool AttachConsole(uint processId);
    static bool IsAdministrator() {
        using (var identity = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
    // GUI only: SMART pass-through for SATA/USB needs administrator rights on Windows. Ask once via UAC;
    // if the user declines, continue with limited access (the window explains what is missing).
    static bool TryElevate() {
        try {
            using (var next = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--no-elevate") { UseShellExecute = true, Verb = "runas" }))
                return next != null;
        } catch (Win32Exception) { return false; }
    }
    static void CleanStaleFolders() {
        try {
            foreach (var dir in new DirectoryInfo(Path.GetTempPath()).GetDirectories("ssdcheck-*")) {
                if (!Regex.IsMatch(dir.Name, "^ssdcheck-[0-9a-f]{32}$") || DateTime.UtcNow - dir.CreationTimeUtc < TimeSpan.FromHours(12)) continue;
                try {
                    var files = dir.GetFiles();
                    if (files.Any(f => f.Name != "smartctl.exe" && f.Name != "drivedb.h" && f.Name != LocalDb) || dir.GetDirectories().Length != 0) continue;
                    foreach (var f in files) f.Delete();
                    dir.Delete();
                } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (System.Security.SecurityException) { }
    }
    static void Fail(bool gui, string message) {
        if (gui) System.Windows.MessageBox.Show(message, "SSDCheck", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        else Console.Error.WriteLine("SSDCheck: " + message);
    }
    [STAThread]
    static int Main(string[] args) {
        bool noElevate = args.Contains("--no-elevate");
        args = args.Where(arg => arg != "--no-elevate").ToArray();
        bool gui = args.Length == 0;
        if (!gui && !Console.IsOutputRedirected) AttachConsole(uint.MaxValue);
        AppDomain.CurrentDomain.UnhandledException += (sender, evt) => { Abort(); Fail(gui, "Lỗi không mong muốn: " + evt.ExceptionObject); };
        try {
            if (args.SequenceEqual(new[] { "--sources" })) {
                folder = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, "ssdcheck-sources-" + Guid.NewGuid().ToString("N"))).FullName;
                string output = folder;
                try {
                    foreach (string name in new[] { "SsdCheck.cs", "Dashboard.cs", "Dashboard.xaml", "app.manifest", "ssdcheck.ico", "make-icon.ps1", "build.ps1", "LICENSE.txt", "smartmontools-COPYING.txt", "drivedb.h", LocalDb }) Extract(name);
                    folder = Directory.CreateDirectory(Path.Combine(output, "third-party")).FullName;
                    Extract("smartmontools-7.5.tar.gz");
                } finally { folder = null; }
                Console.WriteLine(output); return 0;
            }
            bool full = args.Contains("--full"), all = args.Contains("--all");
            args = args.Where(arg => arg != "--full" && arg != "--all").ToArray();
            uint number = 0;
            if (!gui && ((all && args.Length > 0) || args.Length > 2 || (args.Length > 0 && !uint.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out number)) || (args.Length == 2 && !Modes.Contains(args[1])))) {
                Console.Error.WriteLine("Usage: ssdcheck                      (graphical dashboard)\n       ssdcheck --all [--full]        (all disks)\n       ssdcheck <disk> [" + string.Join("|", Modes) + "] [--full]\n       ssdcheck --sources");
                return 2;
            }
            if (!Environment.Is64BitOperatingSystem) { Fail(gui, "SSDCheck cần Windows 64-bit (x64 hoặc ARM64). / SSDCheck requires 64-bit Windows."); return 1; }
            bool admin = IsAdministrator();
            if (gui && !admin && !noElevate && TryElevate()) return 0;
            CleanStaleFolders();
            // Private working folder for the embedded smartctl.exe: owner-only ACL (Administrators when elevated).
            var identity = WindowsIdentity.GetCurrent();
            var owner = admin ? new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) : identity.User;
            var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false); acl.SetOwner(owner);
            acl.AddAccessRule(new FileSystemAccessRule(owner, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder = Path.Combine(Path.GetTempPath(), "ssdcheck-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder, acl); Extract("smartctl.exe"); Extract("drivedb.h"); Extract(LocalDb);
            if (gui) return Dashboard(admin);
            if (args.Length > 0) return Disk(number, args.Length == 2 ? args[1] : "auto", full);
            int status = 0;
            var disks = new List<uint>();
            using (var query = new ManagementObjectSearcher("SELECT Index FROM Win32_DiskDrive"))
            using (var drives = query.Get()) foreach (ManagementBaseObject item in drives) if (item["Index"] != null) disks.Add(Convert.ToUInt32(item["Index"], CultureInfo.InvariantCulture));
            if (disks.Count == 0) { Console.Error.WriteLine("No physical disks found."); return 1; }
            foreach (var index in disks.OrderBy(value => value)) {
                try { status |= Disk(index, "auto", full); } catch (Exception error) { Console.Error.WriteLine("Disk {0}: {1}", index, error.Message); status = 1; }
                Console.WriteLine();
            }
            return status;
        } catch (Exception error) { Fail(gui, error.Message); return 1; }
        finally {
            Abort();
            if (folder != null && Directory.Exists(folder)) {
                for (int attempt = 0; attempt < 5; attempt++) {
                    try {
                        foreach (var name in new[] { "smartctl.exe", "drivedb.h", LocalDb }) { var path = Path.Combine(folder, name); if (File.Exists(path)) File.Delete(path); }
                        Directory.Delete(folder); break;
                    } catch (IOException) { System.Threading.Thread.Sleep(200); } catch (UnauthorizedAccessException) { System.Threading.Thread.Sleep(200); }
                }
            }
        }
    }
}
