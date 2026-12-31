@echo off
setlocal
set "VS_AURALIS=%ProgramFiles%\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat"
if not exist "%VS_AURALIS%" (
  echo Visual Studio C++ x64 build tools were not found at %VS_AURALIS%
  exit /b 1
)
call "%VS_AURALIS%" >nul
if errorlevel 1 exit /b %errorlevel%
pushd "%~dp0"
cl /nologo /std:c++17 /W4 /WX /EHsc pcm_ring_test.cpp /Fe:pcm_ring_test.exe
if errorlevel 1 goto :failed
pcm_ring_test.exe
if errorlevel 1 goto :failed
cl /nologo /std:c++17 /W4 /WX /EHsc format_table_test.cpp /Fe:format_table_test.exe
if errorlevel 1 goto :failed
format_table_test.exe
if errorlevel 1 goto :failed
cl /nologo /std:c++17 /W4 /WX /O2 /EHsc counter_math_test.cpp /Fe:counter_math_test.exe
if errorlevel 1 goto :failed
counter_math_test.exe
if errorlevel 1 goto :failed
cl /nologo /std:c++17 /W4 /WX /O2 /EHsc /DAURALIS_COUNTER_FORCE_PORTABLE=1 counter_math_test.cpp /Fo:counter_math_portable_test.obj /Fe:counter_math_portable_test.exe
if errorlevel 1 goto :failed
counter_math_portable_test.exe
if errorlevel 1 goto :failed
cl /nologo /std:c++17 /W4 /WX /O2 /EHsc stream_boundary_test.cpp /Fe:stream_boundary_test.exe
if errorlevel 1 goto :failed
stream_boundary_test.exe
if errorlevel 1 goto :failed
cl /nologo /std:c++17 /W4 /WX /O2 /EHsc bridge_core_test.cpp /Fe:bridge_core_test.exe
if errorlevel 1 goto :failed
bridge_core_test.exe
if errorlevel 1 goto :failed
cl /nologo /std:c++17 /W4 /WX /O2 /EHsc portcls_buffer_test.cpp /Fe:portcls_buffer_test.exe
if errorlevel 1 goto :failed
portcls_buffer_test.exe
if errorlevel 1 goto :failed
popd
exit /b 0

:failed
popd
exit /b 1
