Unicode true
!include "MUI2.nsh"
!include "x64.nsh"
!ifndef PAYLOAD
  !error "Specify -DPAYLOAD with the self-contained publish directory"
!endif
!ifndef OUTPUT
  !error "Specify -DOUTPUT with the installer EXE path"
!endif
SetCompressor /SOLID lzma
SetCompressorDictSize 64
Name "NL Torque V4"
OutFile "${OUTPUT}"
InstallDir "$EXEDIR\NLTorqueV4"
RequestExecutionLevel user
Icon "../../../web/company-logo.ico"
!define MUI_ABORTWARNING
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
!insertmacro MUI_LANGUAGE "English"

Function .onInit
  StrCpy $INSTDIR "$EXEDIR\NLTorqueV4"
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "This package requires 64-bit Windows."
    Abort
  ${EndIf}
FunctionEnd

Section "NL Torque V4" SEC_APP
  SetShellVarContext current
  SetOutPath "$INSTDIR"
  File /r /x .DS_Store /x data "${PAYLOAD}/*"
  CreateDirectory "$INSTDIR\data\settings\images"
  CreateDirectory "$INSTDIR\data\accounts"
  CreateDirectory "$INSTDIR\data\curve"
  CreateDirectory "$INSTDIR\data\扭矩工具"
  CreateDirectory "$INSTDIR\data\点检"
  SetOutPath "$INSTDIR\data\settings\images"
  SetOverwrite off
  File "../../../web/assets/tools/*.png"
  SetOverwrite on
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateDirectory "$SMPROGRAMS\NL Torque V4"
  CreateShortcut "$SMPROGRAMS\NL Torque V4\NL Torque V4.lnk" "$INSTDIR\NL Torque V4.exe"
  CreateShortcut "$DESKTOP\NL Torque V4.lnk" "$INSTDIR\NL Torque V4.exe"
  WriteRegStr HKCU "Software\NL\TorqueV4" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NLTorqueV4" "DisplayName" "NL Torque V4"
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NLTorqueV4" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NLTorqueV4" "DisplayIcon" "$INSTDIR\NL Torque V4.exe"
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NLTorqueV4" "NoModify" 1
  WriteRegDWORD HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NLTorqueV4" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetShellVarContext current
  !include "${REMOVE_FILES}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  Delete "$DESKTOP\NL Torque V4.lnk"
  Delete "$SMPROGRAMS\NL Torque V4\NL Torque V4.lnk"
  RMDir "$SMPROGRAMS\NL Torque V4"
  DeleteRegKey HKCU "Software\NL\TorqueV4"
  DeleteRegKey HKCU "Software\Microsoft\Windows\CurrentVersion\Uninstall\NLTorqueV4"
SectionEnd
