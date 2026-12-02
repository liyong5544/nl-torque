#include <windows.h>
#include <wchar.h>

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE previous, PWSTR arguments, int show)
{
    WCHAR directory[MAX_PATH];
    DWORD length = GetModuleFileNameW(NULL, directory, ARRAYSIZE(directory));
    if (length != 0 && length < ARRAYSIZE(directory)) {
        WCHAR *filename = wcsrchr(directory, L'\\');
        if (filename != NULL) {
            *filename = L'\0';
            WCHAR script[MAX_PATH];
            WCHAR system[MAX_PATH];
            UINT systemLength = GetSystemDirectoryW(system, ARRAYSIZE(system));
            WCHAR powershell[MAX_PATH];
            if (swprintf_s(script, ARRAYSIZE(script), L"%ls\\Launch-Device.ps1", directory) >= 0 &&
                GetFileAttributesW(script) != INVALID_FILE_ATTRIBUTES &&
                systemLength != 0 && systemLength < ARRAYSIZE(system) &&
                swprintf_s(powershell, ARRAYSIZE(powershell), L"%ls\\WindowsPowerShell\\v1.0\\powershell.exe", system) >= 0) {
                WCHAR command[] = L"powershell.exe -NoProfile -ExecutionPolicy Bypass -File Launch-Device.ps1";
                STARTUPINFOW startup = { .cb = sizeof(startup) };
                PROCESS_INFORMATION process;
                if (CreateProcessW(powershell, command, NULL, NULL, FALSE, CREATE_NO_WINDOW,
                                   NULL, directory, &startup, &process)) {
                    CloseHandle(process.hThread);
                    CloseHandle(process.hProcess);
                    return 0;
                }
            }
        }
    }

    MessageBoxW(NULL, L"无法启动扭矩检测系统。请解压完整运行包后重试。",
                L"NL Torque V4", MB_OK | MB_ICONERROR);
    return 1;
}
