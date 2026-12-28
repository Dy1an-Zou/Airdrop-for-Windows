// SPDX-License-Identifier: MIT
#include "ExplorerCommand.h"
#include <shlwapi.h>
#include <wrl/client.h>
#include <memory>
#include <new>

extern "C" IMAGE_DOS_HEADER __ImageBase;

namespace {
using Microsoft::WRL::ComPtr;
using namespace xiatiao;
LONG liveObjects = 0;

// Explorer can outlive the desktop process. Read the saved app preference
// on demand, sharing deletes so this never blocks the app's atomic rename.
bool EnglishMenu() noexcept {
    try {
        std::wstring path(MaxCommandChars, L'\0');
        auto n = GetEnvironmentVariableW(L"LOCALAPPDATA", path.data(), static_cast<DWORD>(path.size()));
        if (!n || n >= path.size() || path[1] != L':') return false;
        path.resize(n);
        path += L"\\XiatiaoAirDrop\\settings.json";
        const auto file = CreateFileW(path.c_str(), GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
            FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        std::unique_ptr<void, decltype(&CloseHandle)> handle(file, &CloseHandle);
        LARGE_INTEGER size{};
        if (!GetFileSizeEx(file, &size) || size.QuadPart <= 0 || size.QuadPart > 256 * 1024) return false;
        std::string json(static_cast<size_t>(size.QuadPart), '\0');
        DWORD read{};
        if (!ReadFile(file, json.data(), static_cast<DWORD>(json.size()), &read, nullptr) || read != json.size())
            return false;
        // Store writes one flat UTF-8 object and escapes quotes inside values.
        constexpr std::string_view key = "\"Language\"";
        constexpr auto ws = " \r\n\t";
        auto at = json.find(key);
        if (at == json.npos) return false;
        at = json.find_first_not_of(ws, at + key.size());
        if (at == json.npos || json[at] != ':') return false;
        at = json.find_first_not_of(ws, at + 1);
        return at != json.npos && (json.compare(at, 4, "\"en\"") == 0 || json.compare(at, 7, "\"en-US\"") == 0);
    } catch (...) { return false; }
}

HRESULT InstallRoot(std::wstring& root) {
    root.resize(MaxCommandChars);
    auto size = GetModuleFileNameW(reinterpret_cast<HMODULE>(&__ImageBase),
                                   root.data(), static_cast<DWORD>(root.size()));
    if (size == 0 || size >= root.size()) return HRESULT_FROM_WIN32(ERROR_INVALID_NAME);
    root.resize(size);
    constexpr std::wstring_view suffix = L"\\shell\\XiatiaoExplorer.dll";
    if (size <= suffix.size() || _wcsicmp(root.c_str() + size - suffix.size(), suffix.data()) != 0)
        return HRESULT_FROM_WIN32(ERROR_BAD_PATHNAME);
    root.resize(size - suffix.size());
    return S_OK;
}

HRESULT SelectionState(IShellItemArray* items, EXPCMDSTATE* state, DWORD& count) {
    if (!state) return E_POINTER;
    *state = ECS_HIDDEN;
    if (!items) return S_OK;
    HRESULT hr = items->GetCount(&count);
    if (FAILED(hr) || !count) return hr;
    if (count > MaxItems) {
        *state = ECS_DISABLED;
        return S_OK;
    }

    // Query the selection as a whole. Avoid opening files, scanning paths
    // or starting the desktop process on Explorer's menu-construction path.
    SFGAOF attrs{};
    hr = items->GetAttributes(SIATTRIBFLAGS_AND, SFGAO_FILESYSTEM, &attrs);
    if (FAILED(hr) || !(attrs & SFGAO_FILESYSTEM)) return FAILED(hr) ? hr : S_OK;
    hr = items->GetAttributes(SIATTRIBFLAGS_OR, SFGAO_FOLDER, &attrs);
    if (FAILED(hr)) return hr;
    if (attrs & SFGAO_FOLDER) {
        // ZIPs can be both shell folders and ordinary transferable files.
        for (DWORD i = 0; i < count; ++i) {
            ComPtr<IShellItem> item;
            hr = items->GetItemAt(i, &item);
            if (FAILED(hr)) return hr;
            hr = item->GetAttributes(SFGAO_FOLDER | SFGAO_STREAM, &attrs);
            if (FAILED(hr)) return hr;
            if ((attrs & SFGAO_FOLDER) && !(attrs & SFGAO_STREAM)) return S_OK;
        }
    }
    *state = ECS_ENABLED;
    return S_OK;
}

class Command final : public IExplorerCommand {
    LONG refs = 1;
public:
    Command() { InterlockedIncrement(&liveObjects); }
    ~Command() { InterlockedDecrement(&liveObjects); }
    IFACEMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != __uuidof(IExplorerCommand)) return E_NOINTERFACE;
        *out = static_cast<IExplorerCommand*>(this);
        AddRef();
        return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs); }
    IFACEMETHODIMP_(ULONG) Release() override {
        const auto left = InterlockedDecrement(&refs);
        if (!left) delete this;
        return left;
    }
    IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* title) override {
        return title ? SHStrDupW(EnglishMenu() ? L"AirDrop" : L"隔空投送", title) : E_POINTER;
    }
    IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override {
        if (!icon) return E_POINTER;
        *icon = nullptr;
        try {
            std::wstring root;
            HRESULT hr = InstallRoot(root);
            if (FAILED(hr)) return hr;
            return SHStrDupW((root + L"\\XiatiaoAirDrop.exe,0").c_str(), icon);
        } catch (...) { return E_OUTOFMEMORY; }
    }
    IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* text) override {
        return text ? SHStrDupW(EnglishMenu() ? L"Choose a recipient in Airdrop for Windows" :
                                L"在 Airdrop for Windows 中选择接收设备", text) : E_POINTER;
    }
    IFACEMETHODIMP GetCanonicalName(GUID* id) override {
        if (!id) return E_POINTER;
        *id = CommandId;
        return S_OK;
    }
    IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override {
        DWORD count{};
        return SelectionState(items, state, count);
    }
    IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override {
        try {
            EXPCMDSTATE state{};
            DWORD count{};
            HRESULT hr = SelectionState(items, &state, count);
            if (FAILED(hr)) return hr;
            if (state != ECS_ENABLED) return E_INVALIDARG;
            std::wstring root;
            hr = InstallRoot(root);
            if (FAILED(hr)) return hr;
            const auto exe = root + L"\\XiatiaoAirDrop.exe";
            std::wstring line = L"\"" + exe + L"\" --send-files";
            for (DWORD i = 0; i < count; ++i) {
                ComPtr<IShellItem> item;
                hr = items->GetItemAt(i, &item);
                if (FAILED(hr)) return hr;
                PWSTR path = nullptr;
                hr = item->GetDisplayName(SIGDN_FILESYSPATH, &path);
                const std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> owned(path, &CoTaskMemFree);
                if (FAILED(hr) || !path) return FAILED(hr) ? hr : E_INVALIDARG;
                hr = AppendFile(line, path);
                if (FAILED(hr)) return hr;
            }

            // Give Windows the exact application path. No interpreter, PATH
            // search, intermediate file or automatic choice of destination.
            STARTUPINFOW startup{};
            startup.cb = sizeof(startup);
            PROCESS_INFORMATION process{};
            if (!CreateProcessW(exe.c_str(), line.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW,
                                nullptr, root.c_str(), &startup, &process)) return HRESULT_FROM_WIN32(GetLastError());
            CloseHandle(process.hThread);
            CloseHandle(process.hProcess);
            return S_OK;
        } catch (...) { return E_OUTOFMEMORY; }
    }
    IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override {
        if (!flags) return E_POINTER;
        *flags = ECF_DEFAULT;
        return S_OK;
    }
    IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        return E_NOTIMPL;
    }
};

class Factory final : public IClassFactory {
    LONG refs = 1;
public:
    Factory() { InterlockedIncrement(&liveObjects); }
    ~Factory() { InterlockedDecrement(&liveObjects); }
    IFACEMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_IClassFactory) return E_NOINTERFACE;
        *out = static_cast<IClassFactory*>(this);
        AddRef();
        return S_OK;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs); }
    IFACEMETHODIMP_(ULONG) Release() override {
        const auto left = InterlockedDecrement(&refs);
        if (!left) delete this;
        return left;
    }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto* cmd = new(std::nothrow) Command;
        if (!cmd) return E_OUTOFMEMORY;
        HRESULT hr = cmd->QueryInterface(iid, out);
        cmd->Release();
        return hr;
    }
    IFACEMETHODIMP LockServer(BOOL lock) override {
        if (lock) InterlockedIncrement(&liveObjects); else InterlockedDecrement(&liveObjects);
        return S_OK;
    }
};
} // namespace

STDAPI DllGetClassObject(REFCLSID id, REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (id != xiatiao::CommandId) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new(std::nothrow) Factory;
    if (!factory) return E_OUTOFMEMORY;
    HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}
STDAPI DllCanUnloadNow() {
    return InterlockedCompareExchange(&liveObjects, 0, 0) ? S_FALSE : S_OK;
}
