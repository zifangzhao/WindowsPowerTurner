Unicode true
!include "MUI2.nsh"

!ifndef APP_VERSION
  !error "Run build_power_tuner_installer.bat to supply the published app version."
!endif
!ifndef APP_FILE_VERSION
  !error "Run build_power_tuner_installer.bat to supply the published app file version."
!endif

!define APP_NAME "Windows Power Turner"
!define APP_EXE "WindowsPowerTurner.exe"
!define COMPANY_NAME "Windows Power Turner"
!define INSTALL_REG_KEY "Software\WindowsPowerTurner"
!define UNINSTALL_REG_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\WindowsPowerTurner"
!define STARTUP_TASK_NAME "\WindowsPowerTurner Startup"
!define PUBLISH_DIR "..\artifacts\powertuner-publish"
!define OUTPUT_EXE "..\artifacts\WindowsPowerTurner.Setup.exe"

!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "Launch ${APP_NAME}"
!define MUI_FINISHPAGE_RUN_FUNCTION "LaunchInstalledApp"

Name "${APP_NAME} ${APP_VERSION}"
OutFile "${OUTPUT_EXE}"
InstallDir "$ProgramFiles64\${APP_NAME}"
InstallDirRegKey HKLM "${INSTALL_REG_KEY}" "InstallDir"
RequestExecutionLevel admin
SetCompressor /FINAL zlib

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

VIProductVersion "${APP_FILE_VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductName" "${APP_NAME}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "CompanyName" "${COMPANY_NAME}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileDescription" "${APP_NAME} Installer"
VIAddVersionKey /LANG=${LANG_ENGLISH} "FileVersion" "${APP_FILE_VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "ProductVersion" "${APP_VERSION}"
VIAddVersionKey /LANG=${LANG_ENGLISH} "LegalCopyright" "Licensed under the Apache License 2.0"

Section "Install"
  SetOutPath "$INSTDIR"
  File /r "${PUBLISH_DIR}\*"

  WriteRegStr HKLM "${INSTALL_REG_KEY}" "InstallDir" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALL_REG_KEY}" "DisplayName" "${APP_NAME}"
  WriteRegStr HKLM "${UNINSTALL_REG_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKLM "${UNINSTALL_REG_KEY}" "Publisher" "${COMPANY_NAME}"
  WriteRegStr HKLM "${UNINSTALL_REG_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
  WriteRegStr HKLM "${UNINSTALL_REG_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTALL_REG_KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKLM "${UNINSTALL_REG_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTALL_REG_KEY}" "NoRepair" 1

  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Create /TN "${STARTUP_TASK_NAME}" /TR "\$\"$INSTDIR\${APP_EXE}\$\" --startup-minimized" /SC ONLOGON /RL HIGHEST /DELAY 0000:10 /F'
  Pop $0
  StrCmp $0 "0" startup_task_created
  MessageBox MB_OK|MB_ICONEXCLAMATION "Windows Power Turner was installed, but Windows startup could not be enabled. Open the app after installation and choose Enable Startup to retry."
startup_task_created:

  CreateDirectory "$SMPROGRAMS\${APP_NAME}"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"
  CreateShortcut "$SMPROGRAMS\${APP_NAME}\Uninstall ${APP_NAME}.lnk" "$INSTDIR\Uninstall.exe"
  CreateShortcut "$DESKTOP\${APP_NAME}.lnk" "$INSTDIR\${APP_EXE}"

  WriteUninstaller "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Uninstall"
  Delete "$INSTDIR\Uninstall.exe"
  Delete "$INSTDIR\${APP_EXE}"
  Delete "$DESKTOP\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\${APP_NAME}.lnk"
  Delete "$SMPROGRAMS\${APP_NAME}\Uninstall ${APP_NAME}.lnk"
  RMDir "$SMPROGRAMS\${APP_NAME}"
  RMDir /r "$INSTDIR"

  nsExec::ExecToLog '"$SYSDIR\schtasks.exe" /Delete /TN "${STARTUP_TASK_NAME}" /F'
  Pop $0
  DeleteRegKey HKLM "${UNINSTALL_REG_KEY}"
  DeleteRegKey HKLM "${INSTALL_REG_KEY}"
SectionEnd

Function LaunchInstalledApp
  ExecShell "" "$INSTDIR\${APP_EXE}"
FunctionEnd
