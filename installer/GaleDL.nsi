Unicode true
ManifestDPIAware true

!include "MUI2.nsh"
!include "WinMessages.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!insertmacro GetSize

!define APP_NAME "ksu"
!define APP_VERSION "1.5.3"
!define APP_PUBLISHER "ksu"
!define APP_EXE "ksu.exe"
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\ksu"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "..\release\ksu-${APP_VERSION}-Setup.exe"
InstallDir "$LOCALAPPDATA\Programs\ksu"
InstallDirRegKey HKCU "${UNINST_KEY}" "InstallLocation"
RequestExecutionLevel user
BrandingText "${APP_NAME} ${APP_VERSION} · 多线程下载"
SetCompressor /SOLID zlib

VIProductVersion "1.5.3.0"
VIAddVersionKey "ProductName" "${APP_NAME}"
VIAddVersionKey "FileDescription" "${APP_NAME} 安装程序"
VIAddVersionKey "FileVersion" "${APP_VERSION}"
VIAddVersionKey "ProductVersion" "${APP_VERSION}"
VIAddVersionKey "CompanyName" "${APP_PUBLISHER}"
VIAddVersionKey "LegalCopyright" "© 2026 ksu"

!define MUI_ICON "..\GaleDL\Assets\app.ico"
!define MUI_UNICON "..\GaleDL\Assets\app.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEFINISHPAGE_BITMAP "assets\welcome.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH FitControl

!define MUI_WELCOMEPAGE_TITLE "欢迎安装 ksu"
!define MUI_WELCOMEPAGE_TITLE_3LINES
!define MUI_WELCOMEPAGE_TEXT "一个专注速度的下载工具$\r$\n  ·  多连接  ·  断点续传$\r$\n  ·  GitHub 镜像  ·  多源加速$\r$\n  ·  aria2-next 引擎可选$\r$\n  ·  公告  ·  剪贴板  ·  托盘$\r$\n安装到当前用户目录"

!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 ksu"

!define MUI_PAGE_CUSTOMFUNCTION_SHOW WelcomePageShow
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!define MUI_PAGE_CUSTOMFUNCTION_SHOW InstFilesPageShow
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"

; 欢迎页使用微软雅黑；通过 MUI 的 SHOW 回调设置字体和字号。
; 22pt 标题 + 16pt 正文；欢迎页文案压缩为 6 行，避免放大后溢出。
Function WelcomePageShow
  FindWindow $0 "#32770" "" $HWNDPARENT
  StrCmp $0 0 done

  GetDlgItem $1 $0 1001
  StrCmp $1 0 +2
    CreateFont $2 "Microsoft YaHei" "22" "700"
    SendMessage $1 ${WM_SETFONT} $2 1

  GetDlgItem $1 $0 1002
  StrCmp $1 0 done
    CreateFont $2 "Microsoft YaHei" "16" "400"
    SendMessage $1 ${WM_SETFONT} $2 1

done:
FunctionEnd

; 安装页隐藏明细日志和“显示详细信息”按钮，只保留总进度条。
Function InstFilesPageShow
  FindWindow $0 "#32770" "" $HWNDPARENT
  StrCmp $0 0 done
  GetDlgItem $1 $0 1016
  StrCmp $1 0 +2
    ShowWindow $1 ${SW_HIDE}
  GetDlgItem $1 $0 1027
  StrCmp $1 0 done
    ShowWindow $1 ${SW_HIDE}
done:
FunctionEnd

Function .onInit
  SetShellVarContext current
FunctionEnd

Function un.onInit
  SetShellVarContext current
FunctionEnd

Section "主程序" SecMain
  SectionIn RO

  ; 安装页只显示总进度条，不显示滚动的解压文件列表。
  SetDetailsPrint none

  ; 升级安装时先关掉正在运行的新旧版本
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  nsExec::Exec 'taskkill /IM GaleDL.exe /F'
  nsExec::Exec 'taskkill /IM ksu-aria2c.exe /F'
  nsExec::Exec 'taskkill /IM GaleDL-aria2c.exe /F'
  Sleep 400

  ; 从 1.2 的 GaleDL 覆盖升级时清理旧程序、快捷方式和卸载项
  Delete "$SMPROGRAMS\GaleDL\疾风下载器.lnk"
  RMDir "$SMPROGRAMS\GaleDL"
  Delete "$DESKTOP\疾风下载器.lnk"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\GaleDL"
  RMDir /r "$LOCALAPPDATA\Programs\GaleDL"

  SetOutPath "$INSTDIR"
  File "..\release\portable\ksu.exe"

  SetOutPath "$INSTDIR\Engine"
  File /r "..\release\portable\Engine\*.*"

  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  CreateDirectory "$SMPROGRAMS\ksu"
  CreateShortCut "$SMPROGRAMS\ksu\ksu.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  CreateShortCut "$DESKTOP\ksu.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0

  WriteRegStr HKCU "${UNINST_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKCU "${UNINST_KEY}" "Publisher" "${APP_PUBLISHER}"
  WriteRegStr HKCU "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
  WriteRegStr HKCU "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST_KEY}" "NoRepair" 1

  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNINST_KEY}" "EstimatedSize" "$0"

  SetOutPath "$INSTDIR"
SectionEnd

Section "Uninstall"
  nsExec::Exec 'taskkill /IM ${APP_EXE} /F'
  nsExec::Exec 'taskkill /IM ksu-aria2c.exe /F'
  nsExec::Exec 'taskkill /IM GaleDL-aria2c.exe /F'
  Sleep 400

  Delete "$INSTDIR\${APP_EXE}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir /r "$INSTDIR\.ksu-update-backup"
  RMDir /r "$INSTDIR\Engine"

  Delete "$SMPROGRAMS\ksu\ksu.lnk"
  RMDir "$SMPROGRAMS\ksu"
  Delete "$DESKTOP\ksu.lnk"

  MessageBox MB_YESNO|MB_ICONQUESTION "是否同时删除 ksu 的配置和任务记录？$\r$\n$\r$\n已下载的文件不会被删除。" IDNO keepData
    RMDir /r "$LOCALAPPDATA\ksu"
  keepData:

  RMDir /r "$LOCALAPPDATA\GaleDL"
  RMDir /r "$TEMP\ksu-update"
  DeleteRegKey HKCU "${UNINST_KEY}"
  RMDir "$INSTDIR"
SectionEnd
