#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#include <windows.h>
#include <stdio.h>
#include <fcntl.h>
#include <io.h>
#include <wchar.h>

static DWORD run(const wchar_t *arguments) {
    wchar_t command[4096];
    if (swprintf(command, 4096, L"python %ls", arguments) < 0) return 1;
    SECURITY_ATTRIBUTES security = {sizeof(security), NULL, TRUE};
    HANDLE sink = CreateFileW(L"NUL", GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
                             &security, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    STARTUPINFOW start = {0};
    PROCESS_INFORMATION process = {0};
    start.cb = sizeof(start);
    start.dwFlags = STARTF_USESTDHANDLES;
    start.hStdInput = GetStdHandle(STD_INPUT_HANDLE);
    start.hStdOutput = start.hStdError = sink;
    BOOL ok = CreateProcessW(NULL, command, NULL, NULL, TRUE, CREATE_NO_WINDOW, NULL, NULL, &start, &process);
    CloseHandle(sink);
    if (!ok) return GetLastError();
    WaitForSingleObject(process.hProcess, INFINITE);
    DWORD code = 1;
    GetExitCodeProcess(process.hProcess, &code);
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    return code;
}

int wmain(int argc, wchar_t **argv) {
    _setmode(_fileno(stdout), _O_U16TEXT);
    SetEnvironmentVariableW(L"PYTHONIOENCODING", L"utf-8");
    SetEnvironmentVariableW(L"PYTHONUTF8", L"1");
    int checkOnly = argc > 1 && wcscmp(argv[1], L"--check") == 0;
    wprintf(L"正在检查软件运行环境...\n");
    DWORD result = run(L"-c \"import sys,struct; assert sys.version_info[:2]==(3,10) and struct.calcsize('P')==8\"");
    if (result) {
        wprintf(L"请先安装64位 Python 3.10，并启用添加到 PATH 选项。错误码：%lu\n", result);
    } else {
        const wchar_t *verify = L"-c \"import numpy,scipy,sklearn,joblib,nptdms,soundfile,matplotlib,PIL,openpyxl,torch,torchvision; assert numpy.__version__=='2.2.6' and scipy.__version__=='1.15.3' and sklearn.__version__=='1.7.2' and joblib.__version__=='1.5.3'\"";
        result = run(verify);
        if (result && !checkOnly) {
            wprintf(L"需要安装或修复配套组件。是否继续？输入 Y 确认：");
            fflush(stdout);
            int answer = getchar();
            if (answer != 'Y' && answer != 'y') return 1;
            wprintf(L"正在安装配套组件，请保持网络连接...\n");
            result = run(L"-m pip install numpy==2.2.6 scipy==1.15.3 scikit-learn==1.7.2 joblib==1.5.3 nptdms==1.10.0 soundfile==0.13.1 matplotlib Pillow openpyxl");
            if (!result && run(L"-c \"import torch,torchvision\"")) {
                wprintf(L"正在安装检测运行组件，下载时间取决于网络...\n");
                result = run(L"-m pip install torch==2.11.0 torchvision==0.26.0 --index-url https://download.pytorch.org/whl/cpu");
            }
            if (!result) result = run(verify);
        }
        if (result) wprintf(L"运行环境不完整。请运行本工具安装组件，或联系技术支持。错误码：%lu\n", result);
        else wprintf(L"运行环境检查通过，可以启动软件。\n");
    }
    if (!checkOnly) {
        wprintf(L"按回车关闭窗口。\n");
        (void)getchar();
    }
    return result ? 1 : 0;
}
