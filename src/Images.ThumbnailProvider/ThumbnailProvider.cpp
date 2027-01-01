// Images.ThumbnailProvider: Explorer thumbnails for picture formats Windows can't preview.
//
// Explorer loads this DLL in its thumbnail surrogate and hands it the file as a stream. Nothing is
// decoded here: the bytes go to a temporary file, a read-only handle to it goes to
// Images.DecodeHost.exe, which runs in Images' offline AppContainer (no capabilities, so no network
// and none of the user's files but the one handed to it) in a job with a memory cap, and that sends
// back the shrunken picture as BGRA pixels. A file the
// decoder can't read, one it takes too long on, or one it refuses to read unasked (a document or a
// format Images holds back), gets Explorer's generic icon.
//
// Registration (regsvr32 /n /i:user or /i:machine, or plain regsvr32 for the current user) claims
// only the extensions no installed WIC codec or other thumbnail handler covers, and removal deletes
// only the keys that still point here.

#include <windows.h>
#include <aclapi.h>
#include <objbase.h>
#include <propsys.h>
#include <shlobj.h>
#include <shlwapi.h>
#include <thumbcache.h>
#include <userenv.h>
#include <wincodec.h>

#include <algorithm>
#include <cwctype>
#include <new>
#include <string>
#include <vector>

namespace {

HMODULE g_module = nullptr;
LONG g_objects = 0;
LONG g_locks = 0;

// {D9F3348D-983A-41F2-9EF7-5EF418A4D2A4}
constexpr CLSID kClsid = { 0xd9f3348d, 0x983a, 0x41f2, { 0x9e, 0xf7, 0x5e, 0xf4, 0x18, 0xa4, 0xd2, 0xa4 } };
constexpr wchar_t kClsidText[] = L"{D9F3348D-983A-41F2-9EF7-5EF418A4D2A4}";
constexpr wchar_t kProviderName[] = L"Images thumbnail provider";
constexpr wchar_t kThumbnailHandler[] = L"ShellEx\\{e357fccd-a995-4576-b01f-234630154e96}";
constexpr wchar_t kApprovedKey[] = L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Approved";
constexpr wchar_t kHostFileName[] = L"Images.DecodeHost.exe";

constexpr ULONGLONG kMaxFileBytes = 1ull << 30;
constexpr ULONGLONG kReplyTimeoutMs = 20000;
// What the decoder sends first, once it runs at low integrity, and the protocol it speaks.
constexpr BYTE kHelloMark[] = { 'I', 'M', 'D', 'H' };
constexpr BYTE kProtocolVersion = 4;
constexpr SIZE_T kHostMemoryLimit = SIZE_T(3) << 30;
constexpr UINT kMaxEdge = 2560;
constexpr ULONGLONG kStaleTempAge = 60ull * 60 * 10000000;  // an hour, in FILETIME ticks

// The AppContainer Images starts its own decoders in (OfflineSandbox.DecodeHost), and what this
// provider lets it use: its own work folder, and the window station and desktop with the rights
// Images gives it (no reading the screen).
constexpr wchar_t kContainerName[] = L"Images.Sandbox.DecodeHost";
constexpr wchar_t kContainerDisplayName[] = L"Images decoder";
constexpr wchar_t kContainerDescription[] = L"Decodes pictures for Images, without network access.";
constexpr DWORD kModify = 0x000301BF;
constexpr DWORD kWindowStationAccess = 0x00020123;
constexpr DWORD kDesktopAccess = 0x000200C7;
// No clipboard, no other programs' windows, no system-wide settings, its own atoms and desktop.
constexpr DWORD kUiLimits = JOB_OBJECT_UILIMIT_HANDLES | JOB_OBJECT_UILIMIT_READCLIPBOARD |
    JOB_OBJECT_UILIMIT_WRITECLIPBOARD | JOB_OBJECT_UILIMIT_SYSTEMPARAMETERS |
    JOB_OBJECT_UILIMIT_GLOBALATOMS | JOB_OBJECT_UILIMIT_DESKTOP;

// The formats Images decodes that Windows often can't preview. Each is claimed only when nothing
// on the PC already makes its thumbnails.
constexpr const wchar_t* kExtensions[] = {
    L".psd", L".psb", L".jxl", L".avif", L".heic", L".heif", L".hif",
    L".cr2", L".cr3", L".crw", L".nef", L".nrw", L".arw", L".srf", L".sr2", L".dng", L".raf",
    L".rw2", L".orf", L".pef", L".3fr", L".erf", L".mef", L".mrw", L".x3f", L".rwl", L".iiq",
    L".kdc", L".k25", L".dcr", L".srw", L".mos", L".fff", L".gpr", L".bay", L".cap",
    L".tga", L".dds", L".qoi", L".exr", L".hdr", L".xcf", L".ora", L".kra", L".jp2", L".j2k", L".jpf",
    L".jpx", L".dpx", L".pcx", L".sgi",
};

class ScopedHandle {
public:
    explicit ScopedHandle(HANDLE handle = nullptr) noexcept : handle_(handle) {}
    ScopedHandle(const ScopedHandle&) = delete;
    ScopedHandle& operator=(const ScopedHandle&) = delete;
    ~ScopedHandle() { Reset(); }
    HANDLE Get() const noexcept { return handle_; }
    HANDLE Release() noexcept { HANDLE handle = handle_; handle_ = nullptr; return handle; }
    void Reset(HANDLE handle = nullptr) noexcept
    {
        if (handle_ && handle_ != INVALID_HANDLE_VALUE)
            CloseHandle(handle_);
        handle_ = handle;
    }
    bool Valid() const noexcept { return handle_ && handle_ != INVALID_HANDLE_VALUE; }

private:
    HANDLE handle_;
};

std::wstring ModulePath()
{
    std::wstring path(MAX_PATH, L'\0');
    for (;;)
    {
        DWORD length = GetModuleFileNameW(g_module, path.data(), static_cast<DWORD>(path.size()));
        if (length == 0)
            return {};
        if (length < path.size())
        {
            path.resize(length);
            return path;
        }
        path.resize(path.size() * 2);
    }
}

std::wstring ModuleDirectory()
{
    std::wstring path = ModulePath();
    size_t slash = path.find_last_of(L"\\/");
    return slash == std::wstring::npos ? std::wstring() : path.substr(0, slash + 1);
}

std::wstring Lower(std::wstring text)
{
    std::transform(text.begin(), text.end(), text.begin(), [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
    return text;
}

// ---------------------------------------------------------------------------------------------
// The decoder child
// ---------------------------------------------------------------------------------------------

struct Host {
    HANDLE process = nullptr;
    HANDLE job = nullptr;
    HANDLE requests = nullptr;  // our end of the child's stdin
    HANDLE replies = nullptr;   // our end of the child's stdout
};

SRWLOCK g_hostLock = SRWLOCK_INIT;
Host g_host;

// Closing the job ends the child (it was made with kill-on-close); without a job, closing its
// stdin makes it exit once it finishes what it's doing.
void CloseHost(Host& host, bool terminate) noexcept
{
    if (terminate && host.process)
        TerminateProcess(host.process, 1);
    for (HANDLE* handle : { &host.requests, &host.replies, &host.process, &host.job })
    {
        if (*handle)
        {
            CloseHandle(*handle);
            *handle = nullptr;
        }
    }
}

// A folder under %LOCALAPPDATA%Low, which Windows labels low integrity, so the decoder child can
// read and write there after it lowers itself.
std::wstring LowFolder(PCWSTR name)
{
    PWSTR base = nullptr;
    if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppDataLow, KF_FLAG_CREATE, nullptr, &base)))
        return {};
    std::wstring folder = std::wstring(base) + L"\\Images\\" + name + L"\\";
    CoTaskMemFree(base);
    int result = SHCreateDirectoryExW(nullptr, folder.c_str(), nullptr);
    if (result != ERROR_SUCCESS && result != ERROR_ALREADY_EXISTS && result != ERROR_FILE_EXISTS)
        return {};
    return folder;
}

std::wstring TempFolder()
{
    return LowFolder(L"ThumbnailTemp");
}

// The surrogate's environment with TEMP, TMP and the data root moved to the work folder, the way
// Images itself starts the decoder: ImageMagick writes its temporary files there.
std::vector<wchar_t> ChildEnvironment(const std::wstring& workFolder)
{
    std::vector<wchar_t> block;
    auto append = [&block](const std::wstring& entry) {
        block.insert(block.end(), entry.begin(), entry.end());
        block.push_back(L'\0');
    };

    if (LPWCH current = GetEnvironmentStringsW())
    {
        for (LPWCH entry = current; *entry; entry += wcslen(entry) + 1)
        {
            if (_wcsnicmp(entry, L"TEMP=", 5) != 0 && _wcsnicmp(entry, L"TMP=", 4) != 0 &&
                _wcsnicmp(entry, L"IMAGES_DATA_ROOT=", 17) != 0)
                append(entry);
        }
        FreeEnvironmentStringsW(current);
    }

    std::wstring folder = workFolder.substr(0, workFolder.size() - 1);  // without the last backslash
    append(L"TEMP=" + folder);
    append(L"TMP=" + folder);
    append(L"IMAGES_DATA_ROOT=" + folder);
    block.push_back(L'\0');
    return block;
}

// Copies left behind by a surrogate that was killed mid-thumbnail.
void SweepTempFolder()
{
    std::wstring folder = TempFolder();
    if (folder.empty())
        return;
    WIN32_FIND_DATAW found{};
    HANDLE search = FindFirstFileW((folder + L"*").c_str(), &found);
    if (search == INVALID_HANDLE_VALUE)
        return;
    FILETIME now{};
    GetSystemTimeAsFileTime(&now);
    ULONGLONG nowTicks = (ULONGLONG(now.dwHighDateTime) << 32) | now.dwLowDateTime;
    do
    {
        if (found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
            continue;
        ULONGLONG written = (ULONGLONG(found.ftLastWriteTime.dwHighDateTime) << 32) | found.ftLastWriteTime.dwLowDateTime;
        if (nowTicks > written && nowTicks - written > kStaleTempAge)
            DeleteFileW((folder + found.cFileName).c_str());
    } while (FindNextFileW(search, &found));
    FindClose(search);
}

bool ReadExact(const Host& host, void* buffer, size_t length, ULONGLONG deadline);

class ContainerSid {
public:
    ContainerSid() = default;
    ContainerSid(const ContainerSid&) = delete;
    ContainerSid& operator=(const ContainerSid&) = delete;
    ~ContainerSid() { if (sid_) FreeSid(sid_); }

    // The profile is made once, by whichever of Images or this provider starts a decoder first.
    bool Open() noexcept
    {
        HRESULT result = CreateAppContainerProfile(kContainerName, kContainerDisplayName, kContainerDescription, nullptr, 0, &sid_);
        if (result == HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS))
            result = DeriveAppContainerSidFromAppContainerName(kContainerName, &sid_);
        return SUCCEEDED(result) && sid_;
    }
    PSID Get() const noexcept { return sid_; }

private:
    PSID sid_ = nullptr;
};

struct LocalMemory {
    HLOCAL memory = nullptr;
    ~LocalMemory() { if (memory) LocalFree(memory); }
};

// How the container fares in an access list: let in with these rights (by its own entry or the
// one for all app containers), and whether its own entry gives anything more.
struct ContainerAccess {
    bool granted = false;
    bool more = false;
};

ContainerAccess AccessIn(PACL acl, PSID container, DWORD rights)
{
    ContainerAccess access;
    if (!acl)
    {
        access.granted = true;  // no list lets everyone in
        return access;
    }
    BYTE allPackages[SECURITY_MAX_SID_SIZE] = {};
    DWORD size = sizeof(allPackages);
    if (!CreateWellKnownSid(WinBuiltinAnyPackageSid, nullptr, allPackages, &size))
        return access;
    for (DWORD i = 0; i < acl->AceCount; ++i)
    {
        ACE_HEADER* header = nullptr;
        if (!GetAce(acl, i, reinterpret_cast<void**>(&header)) || header->AceType != ACCESS_ALLOWED_ACE_TYPE ||
            (header->AceFlags & INHERIT_ONLY_ACE))
            continue;
        auto ace = reinterpret_cast<ACCESS_ALLOWED_ACE*>(header);
        PSID sid = &ace->SidStart;
        bool own = EqualSid(sid, container) != FALSE;
        if (!own && !EqualSid(sid, allPackages))
            continue;
        if ((ace->Mask & rights) == rights)
            access.granted = true;
        if (own && (ace->Mask & ~rights & ~SYNCHRONIZE))
            access.more = true;
    }
    return access;
}

EXPLICIT_ACCESSW ContainerEntry(PSID container, DWORD rights, ACCESS_MODE mode, DWORD inheritance)
{
    EXPLICIT_ACCESSW entry{};
    entry.grfAccessPermissions = rights;
    entry.grfAccessMode = mode;
    entry.grfInheritance = inheritance;
    entry.Trustee.TrusteeForm = TRUSTEE_IS_SID;
    entry.Trustee.TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP;
    entry.Trustee.ptstrName = static_cast<LPWSTR>(container);
    return entry;
}

// Lets the container into a folder and everything in it, unless it's already let in.
bool AllowFolder(std::wstring folder, PSID container, DWORD rights)
{
    while (folder.size() > 3 && (folder.back() == L'\\' || folder.back() == L'/'))
        folder.pop_back();
    PACL acl = nullptr;
    LocalMemory descriptor;
    if (GetNamedSecurityInfoW(folder.c_str(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &acl, nullptr,
            reinterpret_cast<PSECURITY_DESCRIPTOR*>(&descriptor.memory)) != ERROR_SUCCESS)
        return false;
    if (AccessIn(acl, container, rights).granted)
        return true;

    EXPLICIT_ACCESSW entry = ContainerEntry(container, rights, GRANT_ACCESS, SUB_CONTAINERS_AND_OBJECTS_INHERIT);
    LocalMemory updated;
    if (SetEntriesInAclW(1, &entry, acl, reinterpret_cast<PACL*>(&updated.memory)) != ERROR_SUCCESS)
        return false;
    return SetNamedSecurityInfoW(folder.data(), SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr,
        static_cast<PACL>(updated.memory), nullptr) == ERROR_SUCCESS;
}

// The window station and desktop, which every program needs before its first instruction runs
// (without them user32 fails to load). An entry of the container's that gives more, such as
// reading the screen, is replaced by one with exactly these rights. Best effort, as in Images.
void AllowWindowObject(HANDLE object, PSID container, DWORD rights)
{
    if (!object)
        return;
    PACL acl = nullptr;
    LocalMemory descriptor;
    if (GetSecurityInfo(object, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &acl, nullptr,
            reinterpret_cast<PSECURITY_DESCRIPTOR*>(&descriptor.memory)) != ERROR_SUCCESS)
        return;
    ContainerAccess access = AccessIn(acl, container, rights);
    if (access.granted && !access.more)
        return;

    EXPLICIT_ACCESSW entry = ContainerEntry(container, rights, SET_ACCESS, NO_INHERITANCE);
    LocalMemory updated;
    if (SetEntriesInAclW(1, &entry, acl, reinterpret_cast<PACL*>(&updated.memory)) != ERROR_SUCCESS)
        return;
    SetSecurityInfo(object, SE_WINDOW_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, static_cast<PACL>(updated.memory), nullptr);
}

bool StartHost(Host& host)
{
    std::wstring directory = ModuleDirectory();
    std::wstring exe = directory + kHostFileName;
    if (GetFileAttributesW(exe.c_str()) == INVALID_FILE_ATTRIBUTES)
        return false;

    SweepTempFolder();
    // The container's own work folder, never the DecodeHost folder a low-integrity decoder outside
    // the container uses: once the container is let in by name, Windows keeps others out.
    ContainerSid container;
    std::wstring workFolder = LowFolder(L"DecodeHostOffline");
    if (workFolder.empty() || !container.Open() || !AllowFolder(workFolder, container.Get(), kModify))
        return false;
    // The program folder isn't opened here. An install under Program Files is open to every app
    // container already, and Images opens just its own files in a portable copy the first time it
    // starts a decoder there (OfflineSandbox.AllowProgramFolder), keeping its Data folder out.
    // Until then the child can't start, and Explorer shows the generic icon.
    AllowWindowObject(GetProcessWindowStation(), container.Get(), kWindowStationAccess);
    AllowWindowObject(GetThreadDesktop(GetCurrentThreadId()), container.Get(), kDesktopAccess);
    std::vector<wchar_t> environment = ChildEnvironment(workFolder);

    SECURITY_ATTRIBUTES inheritable{ sizeof(SECURITY_ATTRIBUTES), nullptr, TRUE };
    HANDLE childIn = nullptr, requests = nullptr, replies = nullptr, childOut = nullptr;
    if (!CreatePipe(&childIn, &requests, &inheritable, 0))
        return false;
    ScopedHandle childInHandle(childIn), requestsHandle(requests);
    if (!CreatePipe(&replies, &childOut, &inheritable, 1 << 20))
        return false;
    ScopedHandle repliesHandle(replies), childOutHandle(childOut);
    SetHandleInformation(requests, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(replies, HANDLE_FLAG_INHERIT, 0);
    ScopedHandle nul(CreateFileW(L"NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, &inheritable, OPEN_EXISTING, 0, nullptr));
    if (!nul.Valid())
        return false;

    // Only the child's three standard handles are inherited, whatever else the surrogate has open,
    // and it starts in the container with no capabilities.
    HANDLE inherited[] = { childIn, childOut, nul.Get() };
    SECURITY_CAPABILITIES capabilities{};
    capabilities.AppContainerSid = container.Get();
    SIZE_T attributeSize = 0;
    InitializeProcThreadAttributeList(nullptr, 2, 0, &attributeSize);
    std::vector<BYTE> attributeBuffer(attributeSize);
    auto attributes = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributeBuffer.data());
    if (!InitializeProcThreadAttributeList(attributes, 2, 0, &attributeSize))
        return false;
    if (!UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, inherited, sizeof(inherited), nullptr, nullptr) ||
        !UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES, &capabilities, sizeof(capabilities), nullptr, nullptr))
    {
        DeleteProcThreadAttributeList(attributes);
        return false;
    }

    STARTUPINFOEXW startup{};
    startup.StartupInfo.cb = sizeof(startup);
    startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    startup.StartupInfo.hStdInput = childIn;
    startup.StartupInfo.hStdOutput = childOut;
    startup.StartupInfo.hStdError = nul.Get();
    startup.lpAttributeList = attributes;

    std::wstring commandLine = L"\"" + exe + L"\"";
    PROCESS_INFORMATION process{};
    BOOL started = CreateProcessW(exe.c_str(), commandLine.data(), nullptr, nullptr, TRUE,
        CREATE_NO_WINDOW | CREATE_SUSPENDED | EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
        environment.data(), workFolder.c_str(), &startup.StartupInfo, &process);
    DeleteProcThreadAttributeList(attributes);
    if (!started)
        return false;

    ScopedHandle thread(process.hThread);
    // The decoder only ever runs inside its job: a memory cap, no process but itself (so a decoder
    // bug can't start a program, Ghostscript's included), and ended when the surrogate goes. If the
    // job can't be made or joined, the suspended child is ended before it runs a line.
    HANDLE job = CreateJobObjectW(nullptr, nullptr);
    bool contained = false;
    if (job)
    {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE |
            JOB_OBJECT_LIMIT_PROCESS_MEMORY | JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION |
            JOB_OBJECT_LIMIT_ACTIVE_PROCESS;
        limits.BasicLimitInformation.ActiveProcessLimit = 1;
        limits.ProcessMemoryLimit = kHostMemoryLimit;
        JOBOBJECT_BASIC_UI_RESTRICTIONS ui{ kUiLimits };
        contained = SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits)) &&
            SetInformationJobObject(job, JobObjectBasicUIRestrictions, &ui, sizeof(ui)) &&
            AssignProcessToJobObject(job, process.hProcess);
    }
    if (!contained)
    {
        TerminateProcess(process.hProcess, 1);
        WaitForSingleObject(process.hProcess, 5000);
        CloseHandle(process.hProcess);
        if (job)
            CloseHandle(job);
        return false;
    }

    ResumeThread(process.hThread);
    host.process = process.hProcess;
    host.job = job;
    host.requests = requestsHandle.Release();
    host.replies = repliesHandle.Release();

    // A decoder that couldn't lower its integrity ends without a word, and one from another build
    // says another version: either is ended before it sees a file.
    BYTE hello[sizeof(kHelloMark) + 1] = {};
    if (!ReadExact(host, hello, sizeof(hello), GetTickCount64() + kReplyTimeoutMs) ||
        !std::equal(std::begin(kHelloMark), std::end(kHelloMark), hello) ||
        hello[sizeof(kHelloMark)] != kProtocolVersion)
    {
        CloseHost(host, true);
        return false;
    }
    return true;
}

bool WriteAll(HANDLE pipe, const void* data, size_t length)
{
    auto bytes = static_cast<const BYTE*>(data);
    while (length > 0)
    {
        DWORD written = 0;
        DWORD chunk = static_cast<DWORD>(std::min<size_t>(length, 1 << 20));
        if (!WriteFile(pipe, bytes, chunk, &written, nullptr) || written == 0)
            return false;
        bytes += written;
        length -= written;
    }
    return true;
}

// Waits for the reply without blocking past the deadline, so a decoder that hangs on a bad file
// can't hold Explorer's surrogate.
bool ReadExact(const Host& host, void* buffer, size_t length, ULONGLONG deadline)
{
    auto bytes = static_cast<BYTE*>(buffer);
    while (length > 0)
    {
        DWORD available = 0;
        if (!PeekNamedPipe(host.replies, nullptr, 0, nullptr, &available, nullptr))
            return false;
        if (available == 0)
        {
            if (GetTickCount64() >= deadline)
                return false;
            WaitForSingleObject(host.process, 5);
            continue;
        }

        DWORD read = 0;
        DWORD chunk = static_cast<DWORD>(std::min<size_t>(length, available));
        if (!ReadFile(host.replies, bytes, chunk, &read, nullptr) || read == 0)
            return false;
        bytes += read;
        length -= read;
    }
    return true;
}

template <typename T>
bool ReadValue(const Host& host, T& value, ULONGLONG deadline)
{
    return ReadExact(host, &value, sizeof(T), deadline);
}

// .NET's BinaryWriter prefixes a string with its UTF-8 length, seven bits a byte.
void AppendLength(std::vector<BYTE>& message, UINT32 length)
{
    while (length >= 0x80)
    {
        message.push_back(static_cast<BYTE>(length | 0x80));
        length >>= 7;
    }
    message.push_back(static_cast<BYTE>(length));
}

bool SkipString(const Host& host, ULONGLONG deadline)
{
    UINT32 length = 0;
    for (int shift = 0; ; shift += 7)
    {
        BYTE part = 0;
        if (shift > 28 || !ReadValue(host, part, deadline))
            return false;
        length |= UINT32(part & 0x7F) << shift;
        if (!(part & 0x80))
            break;
    }
    if (length > 64 * 1024)
        return false;
    std::vector<BYTE> ignored(length);
    return length == 0 || ReadExact(host, ignored.data(), length, deadline);
}

enum class SendResult { Sent, HostGone, Failed };

// The decoder reads the file through a handle put into it, never by name (since protocol 2): only reading,
// the file and its size.
constexpr DWORD kHandedFileAccess = FILE_READ_DATA | FILE_READ_ATTRIBUTES | SYNCHRONIZE;

SendResult SendRequest(const Host& host, const std::wstring& path, HANDLE file, UINT maxEdge)
{
    HANDLE handed = nullptr;
    if (!DuplicateHandle(GetCurrentProcess(), file, host.process, &handed, kHandedFileAccess, FALSE, 0))
        return SendResult::HostGone;

    int utf8Length = WideCharToMultiByte(CP_UTF8, 0, path.c_str(), static_cast<int>(path.size()), nullptr, 0, nullptr, nullptr);
    if (utf8Length <= 0)
        return SendResult::Failed;
    std::vector<BYTE> message;
    message.reserve(utf8Length + 16);
    AppendLength(message, static_cast<UINT32>(utf8Length));
    size_t start = message.size();
    message.resize(start + utf8Length);
    WideCharToMultiByte(CP_UTF8, 0, path.c_str(), static_cast<int>(path.size()), reinterpret_cast<char*>(message.data() + start), utf8Length, nullptr, nullptr);
    INT32 fields[] = { static_cast<INT32>(maxEdge), 0 };  // longest edge, frame
    const BYTE* fieldBytes = reinterpret_cast<const BYTE*>(fields);
    message.insert(message.end(), fieldBytes, fieldBytes + sizeof(fields));
    message.push_back(0);  // a plain decode
    // A background read: the host refuses a document, an archive or a held format by its first
    // bytes, whatever the file is called, so a renamed PostScript file never reaches Ghostscript.
    message.push_back(1);
    // The handle's value in the decoder; it closes the handle once it has replied.
    INT64 handle = static_cast<INT64>(reinterpret_cast<INT_PTR>(handed));
    const BYTE* handleBytes = reinterpret_cast<const BYTE*>(&handle);
    message.insert(message.end(), handleBytes, handleBytes + sizeof(handle));
    // A plain decode also says how to bring HDR down: the curve (Reinhard, 4 bytes) and no
    // OpenColorIO view (1 byte). The host waits for both.
    message.insert(message.end(), 5, 0);
    return WriteAll(host.requests, message.data(), message.size()) ? SendResult::Sent : SendResult::HostGone;
}

HRESULT Decode(const std::wstring& path, UINT maxEdge, UINT& width, UINT& height, std::vector<BYTE>& pixels)
{
    ScopedHandle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, 0, nullptr));
    if (!file.Valid())
        return HRESULT_FROM_WIN32(GetLastError());

    AcquireSRWLockExclusive(&g_hostLock);
    struct Unlock { ~Unlock() { ReleaseSRWLockExclusive(&g_hostLock); } } unlock;

    // A child that exited while idle is started again once; one that fails mid-decode isn't, so a
    // bad file costs one wait, not two.
    for (int attempt = 0; attempt < 2; ++attempt)
    {
        if (!g_host.process && !StartHost(g_host))
            return E_FAIL;

        SendResult sent = SendRequest(g_host, path, file.Get(), maxEdge);
        if (sent == SendResult::Failed)
            return E_FAIL;
        if (sent == SendResult::HostGone)
        {
            CloseHost(g_host, true);
            continue;
        }

        ULONGLONG deadline = GetTickCount64() + kReplyTimeoutMs;
        BYTE status = 0;
        if (!ReadValue(g_host, status, deadline))
        {
            CloseHost(g_host, true);
            return E_FAIL;
        }

        if (status == 1)
        {
            // The decoder couldn't read the file. It's still in step, so it stays up.
            if (!SkipString(g_host, deadline) || !SkipString(g_host, deadline))
                CloseHost(g_host, true);
            return E_FAIL;
        }

        INT32 header[3] = {};
        if (status != 0 || !ReadExact(g_host, header, sizeof(header), deadline) ||
            header[0] < 1 || header[1] < 1 || UINT(header[0]) > maxEdge || UINT(header[1]) > maxEdge ||
            INT64(header[2]) != INT64(header[0]) * header[1] * 4)
        {
            CloseHost(g_host, true);
            return E_FAIL;
        }

        pixels.resize(static_cast<size_t>(header[2]));
        if (!ReadExact(g_host, pixels.data(), pixels.size(), deadline))
        {
            CloseHost(g_host, true);
            return E_FAIL;
        }

        width = static_cast<UINT>(header[0]);
        height = static_cast<UINT>(header[1]);
        return S_OK;
    }
    return E_FAIL;
}

// ---------------------------------------------------------------------------------------------
// The thumbnail
// ---------------------------------------------------------------------------------------------

// The decoder picks RAW and a few other formats by extension, so the copy keeps the original's.
std::wstring SafeExtension(PCWSTR name)
{
    PCWSTR dot = PathFindExtensionW(name);
    size_t length = wcslen(dot);
    if (length < 2 || length > 16)
        return {};
    for (size_t i = 1; i < length; ++i)
    {
        if (!std::iswalnum(dot[i]) || dot[i] > 0x7F)
            return {};
    }
    return Lower(dot);
}

HRESULT CopyToTempFile(IStream* stream, std::wstring& path)
{
    std::wstring extension;
    STATSTG stat{};
    if (SUCCEEDED(stream->Stat(&stat, STATFLAG_DEFAULT)))
    {
        if (stat.pwcsName)
        {
            extension = SafeExtension(stat.pwcsName);
            CoTaskMemFree(stat.pwcsName);
        }
        if (stat.cbSize.QuadPart > kMaxFileBytes)
            return HRESULT_FROM_WIN32(ERROR_FILE_TOO_LARGE);
    }

    std::wstring folder = TempFolder();
    if (folder.empty())
        return E_FAIL;
    GUID id{};
    wchar_t name[40] = {};
    if (FAILED(CoCreateGuid(&id)) || StringFromGUID2(id, name, ARRAYSIZE(name)) == 0)
        return E_FAIL;
    path = folder + name + extension;

    ScopedHandle file(CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY, nullptr));
    if (!file.Valid())
        return HRESULT_FROM_WIN32(GetLastError());

    LARGE_INTEGER start{};
    stream->Seek(start, STREAM_SEEK_SET, nullptr);
    std::vector<BYTE> chunk(1 << 20);
    ULONGLONG total = 0;
    HRESULT result = S_OK;
    for (;;)
    {
        ULONG read = 0;
        HRESULT hr = stream->Read(chunk.data(), static_cast<ULONG>(chunk.size()), &read);
        if (FAILED(hr))
        {
            result = hr;
            break;
        }
        if (read == 0)
            break;
        total += read;
        DWORD written = 0;
        if (total > kMaxFileBytes)
        {
            result = HRESULT_FROM_WIN32(ERROR_FILE_TOO_LARGE);
            break;
        }
        if (!WriteFile(file.Get(), chunk.data(), read, &written, nullptr) || written != read)
        {
            result = HRESULT_FROM_WIN32(GetLastError());
            break;
        }
    }

    file.Reset();
    if (SUCCEEDED(result) && total == 0)
        result = E_FAIL;
    if (FAILED(result))
        DeleteFileW(path.c_str());
    return result;
}

HRESULT CreateThumbnailBitmap(UINT width, UINT height, const std::vector<BYTE>& bgra, HBITMAP* bitmap, WTS_ALPHATYPE* alpha)
{
    BITMAPINFO info{};
    info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    info.bmiHeader.biWidth = static_cast<LONG>(width);
    info.bmiHeader.biHeight = -static_cast<LONG>(height);  // top row first, as the decoder sends it
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    info.bmiHeader.biCompression = BI_RGB;
    void* bits = nullptr;
    HBITMAP created = CreateDIBSection(nullptr, &info, DIB_RGB_COLORS, &bits, nullptr, 0);
    if (!created)
        return E_OUTOFMEMORY;
    memcpy(bits, bgra.data(), bgra.size());

    bool translucent = false;
    for (size_t i = 3; i < bgra.size(); i += 4)
    {
        if (bgra[i] != 0xFF)
        {
            translucent = true;
            break;
        }
    }

    *bitmap = created;
    *alpha = translucent ? WTSAT_ARGB : WTSAT_RGB;
    return S_OK;
}

class ThumbnailProvider final : public IInitializeWithStream, public IThumbnailProvider {
public:
    ThumbnailProvider() noexcept { InterlockedIncrement(&g_objects); }
    ThumbnailProvider(const ThumbnailProvider&) = delete;
    ThumbnailProvider& operator=(const ThumbnailProvider&) = delete;

    IFACEMETHODIMP QueryInterface(REFIID iid, void** object) override
    {
        if (!object)
            return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_IInitializeWithStream)
            *object = static_cast<IInitializeWithStream*>(this);
        else if (iid == IID_IThumbnailProvider)
            *object = static_cast<IThumbnailProvider*>(this);
        else
        {
            *object = nullptr;
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }

    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs_); }

    IFACEMETHODIMP_(ULONG) Release() override
    {
        LONG refs = InterlockedDecrement(&refs_);
        if (refs == 0)
            delete this;
        return refs;
    }

    IFACEMETHODIMP Initialize(IStream* stream, DWORD) override
    {
        if (!stream)
            return E_INVALIDARG;
        if (stream_)
            return HRESULT_FROM_WIN32(ERROR_ALREADY_INITIALIZED);
        stream_ = stream;
        stream_->AddRef();
        return S_OK;
    }

    IFACEMETHODIMP GetThumbnail(UINT size, HBITMAP* bitmap, WTS_ALPHATYPE* alpha) override
    {
        if (!bitmap || !alpha)
            return E_POINTER;
        *bitmap = nullptr;
        *alpha = WTSAT_UNKNOWN;
        if (!stream_)
            return E_UNEXPECTED;
        if (size == 0)
            return E_INVALIDARG;

        try
        {
            std::wstring path;
            HRESULT hr = CopyToTempFile(stream_, path);
            if (FAILED(hr))
                return hr;

            // Deleted on every way out, a memory failure mid-decode included.
            struct DeleteCopy
            {
                const std::wstring& path;
                ~DeleteCopy() { DeleteFileW(path.c_str()); }
            } deleteCopy{ path };

            UINT width = 0, height = 0;
            std::vector<BYTE> pixels;
            hr = Decode(path, std::min(size, kMaxEdge), width, height, pixels);
            return SUCCEEDED(hr) ? CreateThumbnailBitmap(width, height, pixels, bitmap, alpha) : hr;
        }
        catch (const std::bad_alloc&)
        {
            return E_OUTOFMEMORY;
        }
    }

private:
    ~ThumbnailProvider()
    {
        if (stream_)
            stream_->Release();
        InterlockedDecrement(&g_objects);
    }

    LONG refs_ = 1;
    IStream* stream_ = nullptr;
};

class ClassFactory final : public IClassFactory {
public:
    IFACEMETHODIMP QueryInterface(REFIID iid, void** object) override
    {
        if (!object)
            return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_IClassFactory)
        {
            *object = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *object = nullptr;
        return E_NOINTERFACE;
    }

    // Static: its lifetime is the module's, counted through LockServer.
    IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
    IFACEMETHODIMP_(ULONG) Release() override { return 1; }

    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID iid, void** object) override
    {
        if (!object)
            return E_POINTER;
        *object = nullptr;
        if (outer)
            return CLASS_E_NOAGGREGATION;
        auto provider = new (std::nothrow) ThumbnailProvider();
        if (!provider)
            return E_OUTOFMEMORY;
        HRESULT hr = provider->QueryInterface(iid, object);
        provider->Release();
        return hr;
    }

    IFACEMETHODIMP LockServer(BOOL lock) override
    {
        if (lock)
            InterlockedIncrement(&g_locks);
        else
            InterlockedDecrement(&g_locks);
        return S_OK;
    }
};

ClassFactory g_factory;

// ---------------------------------------------------------------------------------------------
// Registration
// ---------------------------------------------------------------------------------------------

std::wstring ReadDefault(HKEY root, const std::wstring& key)
{
    DWORD bytes = 0;
    if (RegGetValueW(root, key.c_str(), nullptr, RRF_RT_REG_SZ, nullptr, nullptr, &bytes) != ERROR_SUCCESS || bytes < sizeof(wchar_t))
        return {};
    std::wstring value(bytes / sizeof(wchar_t), L'\0');
    if (RegGetValueW(root, key.c_str(), nullptr, RRF_RT_REG_SZ, nullptr, value.data(), &bytes) != ERROR_SUCCESS)
        return {};
    value.resize(wcsnlen(value.c_str(), value.size()));
    return value;
}

LSTATUS WriteString(HKEY root, const std::wstring& key, PCWSTR name, const std::wstring& value)
{
    return RegSetKeyValueW(root, key.c_str(), name, REG_SZ, value.c_str(),
        static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t)));
}

void DeleteIfEmpty(HKEY root, const std::wstring& key)
{
    HKEY opened = nullptr;
    if (RegOpenKeyExW(root, key.c_str(), 0, KEY_READ, &opened) != ERROR_SUCCESS)
        return;
    DWORD subkeys = 0, values = 0;
    LSTATUS status = RegQueryInfoKeyW(opened, nullptr, nullptr, nullptr, &subkeys, nullptr, nullptr, &values, nullptr, nullptr, nullptr, nullptr);
    RegCloseKey(opened);
    if (status == ERROR_SUCCESS && subkeys == 0 && values == 0)
        RegDeleteKeyW(root, key.c_str());
}

// Extensions an installed WIC decoder reads, the system's and those that came with codec packs
// from the Store, so Windows already makes their thumbnails.
std::vector<std::wstring> WicExtensions()
{
    std::vector<std::wstring> extensions;
    HRESULT init = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    IWICImagingFactory* factory = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))))
    {
        IEnumUnknown* decoders = nullptr;
        if (SUCCEEDED(factory->CreateComponentEnumerator(WICDecoder, WICComponentEnumerateDefault, &decoders)))
        {
            IUnknown* item = nullptr;
            ULONG fetched = 0;
            while (decoders->Next(1, &item, &fetched) == S_OK)
            {
                IWICBitmapCodecInfo* info = nullptr;
                if (SUCCEEDED(item->QueryInterface(IID_PPV_ARGS(&info))))
                {
                    UINT length = 0;
                    if (SUCCEEDED(info->GetFileExtensions(0, nullptr, &length)) && length > 0)
                    {
                        std::wstring list(length, L'\0');
                        if (SUCCEEDED(info->GetFileExtensions(length, list.data(), &length)))
                        {
                            list.resize(wcsnlen(list.c_str(), list.size()));
                            size_t start = 0;
                            while (start <= list.size())
                            {
                                size_t comma = list.find(L',', start);
                                std::wstring part = list.substr(start, comma == std::wstring::npos ? std::wstring::npos : comma - start);
                                part.erase(0, part.find_first_not_of(L' '));
                                part.erase(part.find_last_not_of(L' ') + 1);
                                if (!part.empty())
                                    extensions.push_back(Lower(part));
                                if (comma == std::wstring::npos)
                                    break;
                                start = comma + 1;
                            }
                        }
                    }
                    info->Release();
                }
                item->Release();
            }
            decoders->Release();
        }
        factory->Release();
    }
    if (SUCCEEDED(init))
        CoUninitialize();
    return extensions;
}

bool IsOurs(const std::wstring& value)
{
    return _wcsicmp(value.c_str(), kClsidText) == 0;
}

// True when Windows or another program already makes thumbnails for the extension.
bool HasOtherHandler(const std::wstring& extension, const std::vector<std::wstring>& wicExtensions)
{
    if (std::find(wicExtensions.begin(), wicExtensions.end(), extension) != wicExtensions.end())
        return true;

    for (HKEY root : { HKEY_LOCAL_MACHINE, HKEY_CURRENT_USER })
    {
        std::vector<std::wstring> owners = { extension, L"SystemFileAssociations\\" + extension };
        std::wstring progId = ReadDefault(root, L"Software\\Classes\\" + extension);
        if (!progId.empty())
            owners.push_back(progId);
        for (const std::wstring& owner : owners)
        {
            std::wstring handler = ReadDefault(root, L"Software\\Classes\\" + owner + L"\\" + kThumbnailHandler);
            if (!handler.empty() && !IsOurs(handler))
                return true;
        }
    }
    return false;
}

HRESULT Install(HKEY root)
{
    std::wstring module = ModulePath();
    if (module.empty())
        return HRESULT_FROM_WIN32(GetLastError());

    std::wstring clsidKey = std::wstring(L"Software\\Classes\\CLSID\\") + kClsidText;
    LSTATUS status = WriteString(root, clsidKey, nullptr, kProviderName);
    if (status == ERROR_SUCCESS)
        status = WriteString(root, clsidKey + L"\\InprocServer32", nullptr, module);
    if (status == ERROR_SUCCESS)
        status = WriteString(root, clsidKey + L"\\InprocServer32", L"ThreadingModel", L"Apartment");
    // Read by the shell when the "approved extensions only" policy is on, which is machine-wide.
    if (status == ERROR_SUCCESS && root == HKEY_LOCAL_MACHINE)
        status = WriteString(root, kApprovedKey, kClsidText, kProviderName);
    if (status != ERROR_SUCCESS)
        return HRESULT_FROM_WIN32(status);

    std::vector<std::wstring> wicExtensions = WicExtensions();
    for (PCWSTR extension : kExtensions)
    {
        if (HasOtherHandler(extension, wicExtensions))
            continue;
        status = WriteString(root, std::wstring(L"Software\\Classes\\") + extension + L"\\" + kThumbnailHandler, nullptr, kClsidText);
        if (status != ERROR_SUCCESS)
            return HRESULT_FROM_WIN32(status);
    }

    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    return S_OK;
}

HRESULT Uninstall(HKEY root)
{
    for (PCWSTR extension : kExtensions)
    {
        std::wstring extensionKey = std::wstring(L"Software\\Classes\\") + extension;
        std::wstring handlerKey = extensionKey + L"\\" + kThumbnailHandler;
        if (!IsOurs(ReadDefault(root, handlerKey)))
            continue;
        RegDeleteTreeW(root, handlerKey.c_str());
        DeleteIfEmpty(root, extensionKey + L"\\ShellEx");
        DeleteIfEmpty(root, extensionKey);
    }

    std::wstring clsidKey = std::wstring(L"Software\\Classes\\CLSID\\") + kClsidText;
    RegDeleteTreeW(root, clsidKey.c_str());
    DeleteIfEmpty(root, L"Software\\Classes\\CLSID");
    if (root == HKEY_LOCAL_MACHINE)
        RegDeleteKeyValueW(root, kApprovedKey, kClsidText);

    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    return S_OK;
}

} // namespace

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID reserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    else if (reason == DLL_PROCESS_DETACH && reserved == nullptr)
    {
        // Unloaded while the process lives on: closing the job and pipes ends the decoder child.
        CloseHost(g_host, false);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** object)
{
    if (!object)
        return E_POINTER;
    *object = nullptr;
    if (clsid != kClsid)
        return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(iid, object);
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}

// Plain regsvr32 registers for the current user, which needs no administrator.
STDAPI DllRegisterServer()
{
    return Install(HKEY_CURRENT_USER);
}

STDAPI DllUnregisterServer()
{
    return Uninstall(HKEY_CURRENT_USER);
}

// regsvr32 /n /i:machine (the installer) or /i:user; add /u to remove.
STDAPI DllInstall(BOOL install, PCWSTR commandLine)
{
    HKEY root;
    if (!commandLine || !*commandLine || _wcsicmp(commandLine, L"user") == 0)
        root = HKEY_CURRENT_USER;
    else if (_wcsicmp(commandLine, L"machine") == 0)
        root = HKEY_LOCAL_MACHINE;
    else
        return E_INVALIDARG;
    return install ? Install(root) : Uninstall(root);
}
