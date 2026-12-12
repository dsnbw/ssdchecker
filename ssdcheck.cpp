#include <windows.h>
#include <winioctl.h>
#include <nvme.h>
#include <algorithm>
#include <charconv>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <string_view>
#include <string>
#include <shlobj.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Data.Json.h>
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "windowsapp.lib")

constexpr unsigned remaining(unsigned used) { return used < 100 ? 100 - used : 0; }
static_assert(remaining(0) == 100 && remaining(37) == 63 && remaining(100) == 0 && remaining(255) == 0);

struct Request {
    STORAGE_PROPERTY_ID property = StorageAdapterProtocolSpecificProperty;
    STORAGE_QUERY_TYPE type = PropertyStandardQuery;
    STORAGE_PROTOCOL_SPECIFIC_DATA protocol{};
    BYTE payload[sizeof(NVME_HEALTH_INFO_LOG)]{};
};
static_assert(offsetof(Request, protocol) == offsetof(STORAGE_PROPERTY_QUERY, AdditionalParameters));

struct Reply {
    STORAGE_PROTOCOL_DATA_DESCRIPTOR header{};
    BYTE payload[sizeof(NVME_HEALTH_INFO_LOG)]{};
};

bool decode(const Reply& reply, DWORD returned, NVME_HEALTH_INFO_LOG& health) {
    const auto& header = reply.header;
    const auto& protocol = header.ProtocolSpecificData;
    if (returned < sizeof(header) || returned > sizeof(reply) || header.Version != sizeof(header) ||
        header.Size != sizeof(header) || protocol.ProtocolType != ProtocolTypeNvme || protocol.DataType != NVMeDataTypeLogPage) return false;
    const auto available = returned - offsetof(STORAGE_PROTOCOL_DATA_DESCRIPTOR, ProtocolSpecificData);
    if (protocol.ProtocolDataOffset < sizeof(protocol) || protocol.ProtocolDataOffset > available ||
        protocol.ProtocolDataLength < sizeof(health) || protocol.ProtocolDataLength > available - protocol.ProtocolDataOffset) return false;
    const auto bytes = reinterpret_cast<const BYTE*>(&reply) + offsetof(STORAGE_PROTOCOL_DATA_DESCRIPTOR, ProtocolSpecificData) + protocol.ProtocolDataOffset;
    if (std::all_of(bytes, bytes + sizeof(health), [](BYTE value) { return value == 0; })) return false;
    std::memcpy(&health, bytes, sizeof(health));
    return health.AvailableSpare <= 100 && health.AvailableSpareThreshold <= 100;
}

using namespace winrt::Windows::Data::Json;

int bridge_read(unsigned disk, std::wstring transport) {
    winrt::init_apartment();
    PWSTR folder = nullptr;
    winrt::check_hresult(SHGetKnownFolderPath(FOLDERID_ProgramFiles, 0, nullptr, &folder));
    std::wstring exe = std::wstring(folder) + L"\\smartmontools\\bin\\smartctl.exe";
    CoTaskMemFree(folder);
    std::wstring command = L"smartctl -j -H -A -l ssd -d " + transport + L" /dev/pd" + std::to_wstring(disk);
    SECURITY_ATTRIBUTES security{sizeof(security), nullptr, TRUE};
    winrt::handle reader, writer;
    winrt::check_bool(CreatePipe(reader.put(), writer.put(), &security, 0));
    winrt::check_bool(SetHandleInformation(reader.get(), HANDLE_FLAG_INHERIT, 0));
    STARTUPINFOW startup{sizeof(startup)};
    startup.dwFlags = STARTF_USESTDHANDLES;
    startup.hStdOutput = startup.hStdError = writer.get();
    PROCESS_INFORMATION info{};
    if (!CreateProcessW(exe.c_str(), command.data(), nullptr, nullptr, TRUE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &info)) {
        std::fprintf(stderr, "Cannot start smartctl (Win32 %lu). Install smartmontools in Program Files.\n", GetLastError());
        return 1;
    }
    winrt::handle process{info.hProcess}, thread{info.hThread};
    writer.close();
    std::string text;
    char block[4096];
    DWORD count = 0;
    while (ReadFile(reader.get(), block, sizeof(block), &count, nullptr) && count) {
        if (text.size() + count > 1024 * 1024) throw std::runtime_error("SMART response too large");
        text.append(block, count);
    }
    winrt::check_bool(WaitForSingleObject(process.get(), INFINITE) == WAIT_OBJECT_0);
    DWORD status;
    winrt::check_bool(GetExitCodeProcess(process.get(), &status));
    if ((status & 3) || status > 255) {
        std::fprintf(stderr, "Disk %u: SMART unavailable (smartctl %lu). Check permissions and USB bridge type.\n", disk, status);
        return 1;
    }
    auto report = JsonObject::Parse(winrt::to_hstring(text));
    int used = -1;
    auto nvme = report.GetNamedObject(L"nvme_smart_health_information_log", nullptr);
    double wear = nvme ? nvme.GetNamedNumber(L"percentage_used", -1) : -1;
    auto stats = report.GetNamedObject(L"ata_device_statistics", nullptr);
    if (stats) for (auto page : stats.GetNamedArray(L"pages")) {
        if (page.GetObject().GetNamedNumber(L"number", -1) != 7) continue;
        for (auto item : page.GetObject().GetNamedArray(L"table")) {
            auto entry = item.GetObject();
            if (entry.GetNamedNumber(L"offset", -1) == 8 && entry.GetNamedObject(L"flags").GetNamedBoolean(L"valid", false)) wear = entry.GetNamedNumber(L"value", -1);
        }
    }
    if (wear >= 0 && wear <= 255 && int(wear) == wear) used = int(wear);
    auto endurance = report.GetNamedObject(L"endurance_used", nullptr);
    double scsi = endurance ? endurance.GetNamedNumber(L"current_percent", -1) : -1;
    if (used < 0 && scsi >= 0 && scsi <= 255 && int(scsi) == scsi) used = int(scsi);
    auto smart = report.GetNamedObject(L"smart_status", nullptr);
    bool has_health = smart && smart.HasKey(L"passed");
    if (!has_health && used < 0) {
        std::fprintf(stderr, "Disk %u: no usable SMART health or endurance data (smartctl %lu).\n", disk, status);
        return 1;
    }
    std::printf("Disk %u: SMART %s", disk, !has_health ? "unknown" : smart.GetNamedBoolean(L"passed") ? "PASS" : "FAIL");
    auto messages = report.GetNamedObject(L"smartctl").GetNamedArray(L"messages", nullptr);
    if (messages) for (auto message : messages) {
        if (message.GetObject().GetNamedString(L"string", L"") == L"Warning: This result is based on an Attribute check.") std::printf(" (attribute check only)");
    }
    std::printf("; ");
    if (used < 0) std::printf("endurance unknown");
    else std::printf("endurance used %d%s%%; estimated endurance remaining %u%%", used, used == 255 ? "+" : "", remaining(used));
    std::printf("; smartctl status 0x%02lX\n", status);
    return 0;
}

int main(int argc, char** argv) try {
    const std::string_view arg = argc == 2 || argc == 3 ? argv[1] : "";
    const std::string_view transport = argc == 3 ? argv[2] : "auto";
    constexpr std::string_view modes[]{"auto", "ata", "sat", "sat,12", "sat,16", "scsi", "sntasmedia", "sntjmicron", "sntrealtek"};
    unsigned disk = 0;
    const auto parsed = std::from_chars(arg.data(), arg.data() + arg.size(), disk);
    if (parsed.ec != std::errc{} || parsed.ptr != arg.data() + arg.size() || std::find(std::begin(modes), std::end(modes), transport) == std::end(modes)) {
        std::fputs("Usage: ssdcheck <disk number> [auto|ata|sat|sat,12|sat,16|scsi|sntasmedia|sntjmicron|sntrealtek]\n", stderr);
        return 2;
    }
    if (transport != "auto") return bridge_read(disk, std::wstring(transport.begin(), transport.end()));
    char path[64];
    std::snprintf(path, sizeof(path), "\\\\.\\PhysicalDrive%u", disk);
    HANDLE drive = CreateFileA(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
    if (drive == INVALID_HANDLE_VALUE) {
        std::fprintf(stderr, "%s: cannot open (Win32 %lu)\n", path, GetLastError());
        return 1;
    }
    Request request;
    STORAGE_PROPERTY_QUERY bus_query{StorageDeviceProperty, PropertyStandardQuery, {}};
    STORAGE_DEVICE_DESCRIPTOR descriptor{};
    DWORD size = 0;
    if (DeviceIoControl(drive, IOCTL_STORAGE_QUERY_PROPERTY, &bus_query, sizeof(bus_query), &descriptor, sizeof(descriptor), &size, nullptr) &&
        size >= offsetof(STORAGE_DEVICE_DESCRIPTOR, BusType) + sizeof(descriptor.BusType) && descriptor.BusType != BusTypeNvme) {
        CloseHandle(drive);
        return bridge_read(disk, L"auto");
    }
    auto& protocol = request.protocol;
    protocol.ProtocolType = ProtocolTypeNvme;
    protocol.DataType = NVMeDataTypeLogPage;
    protocol.ProtocolDataRequestValue = NVME_LOG_PAGE_HEALTH_INFO;
    protocol.ProtocolDataOffset = sizeof(protocol);
    protocol.ProtocolDataLength = sizeof(request.payload);
    Reply reply;
    DWORD returned = 0;
    BOOL ok = DeviceIoControl(drive, IOCTL_STORAGE_QUERY_PROPERTY, &request, sizeof(request), &reply, sizeof(reply), &returned, nullptr);
    CloseHandle(drive);
    NVME_HEALTH_INFO_LOG health{};
    if (!ok || !decode(reply, returned, health)) {
        return bridge_read(disk, L"auto");
    }
    const unsigned used = health.PercentageUsed;
    std::printf("%s: endurance used %u%s%%; estimated endurance remaining %u%%; critical warning 0x%02X\n",
                path, used, used == 255 ? "+" : "", remaining(used), unsigned(health.CriticalWarning.AsUchar));
    return 0;
} catch (const winrt::hresult_error& error) {
    std::fprintf(stderr, "SMART unavailable: %s\n", winrt::to_string(error.message()).c_str());
    return 1;
} catch (const std::exception& error) {
    std::fprintf(stderr, "SMART unavailable: %s\n", error.what());
    return 1;
}
