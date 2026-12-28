// SPDX-License-Identifier: MIT
#pragma once
#include <windows.h>
#include <shobjidl.h>
#include <string>
#include <string_view>

namespace xiatiao {
inline constexpr CLSID CommandId =
    {0xbee0f6e5, 0x4e1b, 0x4e01, {0x88, 0x49, 0x96, 0x22, 0x0a, 0x02, 0x2f, 0x5a}};
inline constexpr DWORD MaxItems = 256; // Same as SenderController.AddFiles.
inline constexpr size_t MaxCommandChars = 32767; // CreateProcessW includes the terminating NUL.

// The filesystem path comes from SIGDN_FILESYSPATH. Accept only absolute
// paths to files. Windows filenames cannot contain quotes or end in a slash,
// so a quoted path is exactly one argument even with &, %, spaces or Unicode.
inline HRESULT AppendFile(std::wstring& line, std::wstring_view path) {
    const bool local = path.size() >= 4 && path[1] == L':' && path[2] == L'\\' &&
        ((path[0] >= L'A' && path[0] <= L'Z') || (path[0] >= L'a' && path[0] <= L'z'));
    const bool network = path.size() > 4 && path.substr(0, 2) == L"\\\\" &&
        path[2] != L'.' && path[2] != L'\\';
    if ((!local && !network) || path.back() == L'\\' || path.find_first_of(L"\"/\r\n") != path.npos ||
        path.find(L'\0') != path.npos) return E_INVALIDARG;
    if (line.size() + path.size() + 4 > MaxCommandChars)
        return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);
    line += L" \"";
    line += path;
    line += L'"';
    return S_OK;
}
} // namespace xiatiao
