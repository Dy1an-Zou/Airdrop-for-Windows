// SPDX-License-Identifier: MIT
// Build-only executable. The registered branch queries a real COM object
// but never invokes it. The isolated branch can launch only a copy of itself.
#include "ExplorerCommand.h"
#include <shlobj.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <vector>

namespace {
using Microsoft::WRL::ComPtr;
using namespace xiatiao;
using Memory = std::unique_ptr<void, decltype(&CoTaskMemFree)>;

void Require(bool ok, const char* name) {
    if (!ok) throw std::runtime_error(name);
}
void Check(HRESULT hr, const char* name) {
    if (FAILED(hr)) {
        std::fprintf(stderr, "%s: 0x%08lX\n", name, static_cast<unsigned long>(hr));
        throw std::runtime_error(name);
    }
}

std::wstring OwnPath() {
    std::wstring path(MaxCommandChars, L'\0');
    const auto n = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
    Require(n && n < path.size(), "module path");
    path.resize(n);
    return path;
}
std::wstring Parent(const std::wstring& path) {
    const auto n = path.find_last_of(L'\\');
    Require(n != path.npos, "no parent path");
    return path.substr(0, n);
}
void WriteNew(const std::wstring& file, const std::wstring& content) {
    HANDLE h = CreateFileW(file.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    Require(h != INVALID_HANDLE_VALUE, "create exclusive fixture file");
    DWORD written{};
    auto bytes = static_cast<DWORD>(content.size() * sizeof(wchar_t));
    const BOOL ok = WriteFile(h, content.data(), bytes, &written, nullptr);
    CloseHandle(h);
    Require(ok && written == bytes, "write fixture");
}
int Record(int argc, wchar_t** argv) {
    const auto home = Parent(OwnPath());
    Require(GetFileAttributesW((home + L"\\isolated.marker").c_str()) != INVALID_FILE_ATTRIBUTES,
            "refuse to act as a fixture outside isolation");
    const auto turn = std::to_wstring(argc - 2);
    std::wstring actual;
    for (int i = 1; i < argc; ++i) actual += std::wstring(argv[i]) + L"\n";
    auto name = home + L"\\observed-" + turn;
    WriteNew(name + L".tmp", actual);
    Require(MoveFileW((name + L".tmp").c_str(), (name + L".args").c_str()) != FALSE, "publish arguments");
    return 0;
}
void ReadDelivery(const std::wstring& home, const std::vector<std::wstring>& paths) {
    auto name = home + L"\\observed-" + std::to_wstring(paths.size()) + L".args";
    DWORD wait = 0;
    while (GetFileAttributesW(name.c_str()) == INVALID_FILE_ATTRIBUTES && wait++ < 500) Sleep(20);
    HANDLE h = CreateFileW(name.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                           FILE_ATTRIBUTE_NORMAL, nullptr);
    Require(h != INVALID_HANDLE_VALUE, "mock desktop did not receive arguments");
    std::wstring data(MaxCommandChars, L'\0');
    DWORD bytes{};
    BOOL ok = ReadFile(h, data.data(), static_cast<DWORD>(data.size() * sizeof(wchar_t)), &bytes, nullptr);
    CloseHandle(h);
    Require(ok && bytes % sizeof(wchar_t) == 0, "read arguments");
    data.resize(bytes / sizeof(wchar_t));
    std::wstring wanted = L"--send-files\n";
    for (const auto& path : paths) wanted += path + L"\n";
    Require(wanted == data, "exact selected file arguments");
}
ComPtr<IShellItemArray> Selection(const std::vector<std::wstring>& paths) {
    std::vector<Memory> objects;
    std::vector<PCIDLIST_ABSOLUTE> pidls;
    for (const auto& path : paths) {
        PIDLIST_ABSOLUTE pidl = nullptr;
        Check(SHParseDisplayName(path.c_str(), nullptr, &pidl, 0, nullptr), "parse actual shell item");
        objects.emplace_back(pidl, &CoTaskMemFree);
        pidls.push_back(pidl);
    }
    ComPtr<IShellItemArray> selection;
    Check(SHCreateShellItemArrayFromIDLists(static_cast<UINT>(pidls.size()), pidls.data(), &selection),
          "create actual shell item array");
    return selection;
}
void State(IExplorerCommand* cmd, IShellItemArray* items, EXPCMDSTATE wanted) {
    EXPCMDSTATE state{};
    Check(cmd->GetState(items, FALSE, &state), "state");
    Require(state == wanted, "selection visibility");
}
void Inspect(IExplorerCommand* cmd, const std::wstring& home, bool english) {
    const std::wstring exe = home + L"\\XiatiaoAirDrop.exe";
    const std::wstring dll = home + L"\\shell\\XiatiaoExplorer.dll";
    auto one = Selection({exe});
    auto two = Selection({exe, dll});
    auto folder = Selection({home + L"\\shell"});
    State(cmd, nullptr, ECS_HIDDEN);
    State(cmd, one.Get(), ECS_ENABLED);
    State(cmd, two.Get(), ECS_ENABLED);
    State(cmd, folder.Get(), ECS_HIDDEN);
    CLSID id{};
    Check(cmd->GetCanonicalName(&id), "canonical name");
    Require(id == CommandId, "command identity");
    EXPCMDFLAGS flags{};
    Check(cmd->GetFlags(&flags), "flags");
    Require(flags == ECF_DEFAULT, "expected a top-level leaf");
    LPWSTR text = nullptr;
    Check(cmd->GetTitle(two.Get(), &text), "title");
    Memory title(text, &CoTaskMemFree);
    Require(text && std::wstring_view(text) == (english ? L"AirDrop" : L"隔空投送"), "expected title");
    Check(cmd->GetIcon(one.Get(), &text), "icon");
    Memory icon(text, &CoTaskMemFree);
    Require(text && !_wcsicmp(text, (exe + L",0").c_str()), "expected application icon");
    Check(cmd->GetToolTip(one.Get(), &text), "tooltip");
    Memory hint(text, &CoTaskMemFree);
    Require(text && std::wstring_view(text) == (english ? L"Choose a recipient in Airdrop for Windows" :
            L"在 Airdrop for Windows 中选择接收设备"), "product name in tooltip");
}
void CheckLanguages(IExplorerCommand* cmd, const std::wstring& home) {
    // Only this isolated process and its mock child see the temporary profile.
    Require(SetEnvironmentVariableW(L"LOCALAPPDATA", home.c_str()) != FALSE, "isolate preferences");
    const auto folder = home + L"\\XiatiaoAirDrop";
    Require(CreateDirectoryW(folder.c_str(), nullptr) != FALSE, "temporary preference folder");
    const auto prefs = folder + L"\\settings.json";
    Inspect(cmd, home, false);
    for (const auto language : { "en", "zh-CN", "en-US", "unknown" }) {
        const std::string json = std::string("{\n  \"Name\": \"en\",\n  \"Language\": \"") + language + "\"\n}";
        auto file = CreateFileW(prefs.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        Require(file != INVALID_HANDLE_VALUE, "temporary settings");
        DWORD written{};
        const auto ok = WriteFile(file, json.data(), static_cast<DWORD>(json.size()), &written, nullptr);
        CloseHandle(file);
        Require(ok && written == json.size(), "write preferences");
        Inspect(cmd, home, std::string_view(language).substr(0, 2) == "en");
    }
    std::puts("PASS: Explorer titles and tooltips follow Chinese, English and default preferences without reloading");
}
void Boundaries() {
    std::wstring line;
    Require(FAILED(AppendFile(line, L"--shutdown")), "non-path option");
    Require(FAILED(AppendFile(line, L"C:\\bad\" --hidden")), "embedded quote");
    Require(FAILED(AppendFile(line, L"C:\\folder\\")), "trailing separator");
    Require(line.empty(), "invalid arguments do not mutate command");
    const std::wstring file = L"C:\\a";
    line.resize(MaxCommandChars - 4 - file.size(), L'x');
    Check(AppendFile(line, file), "largest command");
    Require(line.size() == MaxCommandChars - 1, "exact command boundary");
    line.resize(MaxCommandChars - 3 - file.size(), L'x');
    Require(AppendFile(line, file) == HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE), "oversize command");
}
template <typename T>
T Export(HMODULE module, const char* name) {
    const auto raw = GetProcAddress(module, name);
    Require(raw != nullptr, "COM export");
    T fn;
    static_assert(sizeof(fn) == sizeof(raw));
    std::memcpy(&fn, &raw, sizeof(fn));
    return fn;
}
void Isolated(const std::wstring& sourceDll) {
    const auto self = OwnPath();
    const std::wstring home = Parent(self) + L"\\虾条 Mock " + std::to_wstring(GetCurrentProcessId());
    Require(CreateDirectoryW(home.c_str(), nullptr) != FALSE, "isolated folder");
    Require(CreateDirectoryW((home + L"\\shell").c_str(), nullptr) != FALSE, "shell folder");
    WriteNew(home + L"\\isolated.marker", L"test");
    const auto dll = home + L"\\shell\\XiatiaoExplorer.dll";
    Require(CopyFileW(sourceDll.c_str(), dll.c_str(), TRUE) != FALSE, "copy extension");
    Require(CopyFileW(self.c_str(), (home + L"\\XiatiaoAirDrop.exe").c_str(), TRUE) != FALSE, "copy mock desktop");
    HMODULE module = LoadLibraryExW(dll.c_str(), nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    Require(module != nullptr, "load extension");
    const auto get = Export<LPFNGETCLASSOBJECT>(module, "DllGetClassObject");
    const auto ready = Export<LPFNCANUNLOADNOW>(module, "DllCanUnloadNow");
    Require(ready() == S_OK, "idle DLL");
    {
        ComPtr<IClassFactory> factory;
        Require(get(GUID_NULL, IID_PPV_ARGS(&factory)) == CLASS_E_CLASSNOTAVAILABLE, "reject unrelated CLSID");
        Check(get(CommandId, IID_PPV_ARGS(&factory)), "factory");
        Require(ready() == S_FALSE, "factory lifetime");
        ComPtr<IExplorerCommand> cmd;
        Check(factory->CreateInstance(nullptr, IID_PPV_ARGS(&cmd)), "command");
        factory.Reset();
        Require(ready() == S_FALSE, "command lifetime");
        CheckLanguages(cmd.Get(), home);
        Require(FAILED(cmd->Invoke(nullptr, nullptr)), "empty invocation");
        auto folder = Selection({home + L"\\shell"});
        Require(FAILED(cmd->Invoke(folder.Get(), nullptr)), "folder invocation");
        const auto first = home + L"\\旅行 照片 & 100%.txt";
        const auto second = home + L"\\--shutdown (2).txt";
        WriteNew(first, L"1");
        WriteNew(second, L"2");
        auto mixed = Selection({first, home + L"\\shell"});
        State(cmd.Get(), mixed.Get(), ECS_HIDDEN);
        Require(FAILED(cmd->Invoke(mixed.Get(), nullptr)), "partial invocation");
        auto one = Selection({first});
        Check(cmd->Invoke(one.Get(), nullptr), "single invocation");
        ReadDelivery(home, {first});
        auto two = Selection({first, second});
        Check(cmd->Invoke(two.Get(), nullptr), "multi invocation");
        ReadDelivery(home, {first, second});
    }
    Require(ready() == S_OK, "extension unload after release");
    FreeLibrary(module);
    std::puts("PASS: isolated IExplorerCommand, Unicode arguments, single/multi Invoke into mock, folders, limits and unload");
}
} // namespace

int wmain(int argc, wchar_t** argv) {
    try {
        if (argc >= 3 && std::wstring_view(argv[1]) == L"--send-files") return Record(argc, argv);
        Require(argc == 3 || (argc == 4 && std::wstring_view(argv[1]) == L"--registered" &&
            std::wstring_view(argv[3]) == L"en"), "expected --isolated <DLL> or --registered <installation directory> [en]");
        Check(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED), "initialize COM");
        Boundaries();
        if (std::wstring_view(argv[1]) == L"--registered") {
            ComPtr<IExplorerCommand> cmd;
            Check(CoCreateInstance(CommandId, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&cmd)), "registered command");
            Inspect(cmd.Get(), argv[2], argc == 4);
            std::puts("PASS: registered COM command, title, canonical ID, icon, single/multiple files and folders. Invoke not called.");
        } else {
            Require(std::wstring_view(argv[1]) == L"--isolated", "unknown probe mode");
            Isolated(argv[2]);
        }
        CoUninitialize();
        return 0;
    } catch (const std::exception& ex) {
        std::fprintf(stderr, "FAIL: %s\n", ex.what());
        return 1;
    }
}
