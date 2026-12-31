@echo off
setlocal
set "AURALIS_REVIEW_VCVARS=%ProgramFiles%\Microsoft Visual Studio\18\Community\VC\Auxiliary\Build\vcvars64.bat"
if not exist "%AURALIS_REVIEW_VCVARS%" exit /b 1
call "%AURALIS_REVIEW_VCVARS%" >nul
if errorlevel 1 exit /b %errorlevel%
pushd "%~dp0..\.."
if not exist artifacts mkdir artifacts
cl /nologo /std:c++17 /W4 /WX /O2 /EHsc tests\bridge-review\bridge_protocol_review.cpp /Fo:artifacts\bridge-protocol-review.obj /Fe:artifacts\bridge-protocol-review.exe
if errorlevel 1 goto :failed
artifacts\bridge-protocol-review.exe artifacts\bridge-protocol-review.json
set "AURALIS_REVIEW_EXIT=%errorlevel%"
popd
exit /b %AURALIS_REVIEW_EXIT%
:failed
popd
exit /b 1
