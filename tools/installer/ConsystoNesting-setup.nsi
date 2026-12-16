; Установщик Consysto Nesting (NSIS, без прав администратора)
Unicode true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "FileFunc.nsh"

!ifndef PAYLOAD
  !error "PAYLOAD required"
!endif
!ifndef OUTPUT
  !error "OUTPUT required"
!endif
!ifndef VERSION
  !error "VERSION required"
!endif
!ifndef ESTIMATED_SIZE
  !error "ESTIMATED_SIZE required"
!endif
!ifndef PROCESS_CHECK
  !error "PROCESS_CHECK required"
!endif
!ifndef ICON
  !error "ICON required"
!endif

!define APP_EXE "Consysto.Nesting.Desktop.exe"
!define UNINSTALL_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\ConsystoNesting"
!define OLD_DIR "$INSTDIR\.old"
Var PreviousDir
Var IsUpdate

Name "Consysto Nesting"
OutFile "${OUTPUT}"
InstallDir "$LOCALAPPDATA\Programs\Consysto Nesting"
RequestExecutionLevel user
SetCompressor /SOLID lzma
AllowSkipFiles off

VIProductVersion "${VERSION}"
VIAddVersionKey /LANG=1049 "ProductName" "Consysto Nesting"
VIAddVersionKey /LANG=1049 "FileDescription" "Установщик Consysto Nesting"
VIAddVersionKey /LANG=1049 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1049 "LegalCopyright" "Consysto · Egor Chayka"
VIAddVersionKey /LANG=1033 "ProductName" "Consysto Nesting"
VIAddVersionKey /LANG=1033 "FileDescription" "Consysto Nesting Setup"
VIAddVersionKey /LANG=1033 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1033 "LegalCopyright" "Consysto · Egor Chayka"

!define MUI_ABORTWARNING
!define MUI_ICON "${ICON}"
!define MUI_UNICON "${ICON}"
!define MUI_WELCOMEPAGE_TEXT "$(WelcomeText)"
!insertmacro MUI_PAGE_WELCOME
!define MUI_COMPONENTSPAGE_NODESC
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "$(RunText)"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH

!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_LANGUAGE "English"

LangString WelcomeText ${LANG_RUSSIAN} "Установка Consysto Nesting ${VERSION} для текущего пользователя.$\r$\n$\r$\nПапка: $INSTDIR$\r$\n$\r$\nЛицензии (%APPDATA%\Consysto\licenses) и настройки сохраняются."
LangString WelcomeText ${LANG_ENGLISH} "Install Consysto Nesting ${VERSION} for the current user.$\r$\n$\r$\nFolder: $INSTDIR$\r$\n$\r$\nLicenses and user settings are preserved."
LangString AppSection ${LANG_RUSSIAN} "Программа и ярлык в меню «Пуск»"
LangString AppSection ${LANG_ENGLISH} "Application and Start menu shortcut"
LangString DesktopSection ${LANG_RUSSIAN} "Ярлык на рабочем столе"
LangString DesktopSection ${LANG_ENGLISH} "Desktop shortcut"
LangString HelpShortcut ${LANG_RUSSIAN} "Справка Consysto Nesting"
LangString HelpShortcut ${LANG_ENGLISH} "Consysto Nesting Help"
LangString HelpFile ${LANG_RUSSIAN} "Consysto-Nesting-Help.html"
LangString HelpFile ${LANG_ENGLISH} "Consysto-Nesting-Help-en.html"
LangString RunText ${LANG_RUSSIAN} "Запустить Consysto Nesting"
LangString RunText ${LANG_ENGLISH} "Run Consysto Nesting"
LangString CloseApp ${LANG_RUSSIAN} "Consysto Nesting (или MCP-сервер) запущен из папки установки. Закройте программу и нажмите «Повторить»."
LangString CloseApp ${LANG_ENGLISH} "Consysto Nesting (or its MCP server) is running from the installation folder. Close it and click Retry."
LangString CloseAppUpdate ${LANG_RUSSIAN} "Consysto Nesting (или MCP-сервер) ещё закрывается. Подождите несколько секунд или закройте окно и нажмите «Повторить»."
LangString CloseAppUpdate ${LANG_ENGLISH} "Consysto Nesting (or its MCP server) is still closing. Wait a moment or close the window and click Retry."
LangString ProcessCheckFailed ${LANG_RUSSIAN} "Не удалось проверить запущенные копии ${APP_EXE}. Операция остановлена."
LangString ProcessCheckFailed ${LANG_ENGLISH} "Unable to check running copies of ${APP_EXE}. Operation stopped."
LangString RequiresX64 ${LANG_RUSSIAN} "Требуется 64-разрядная Windows."
LangString RequiresX64 ${LANG_ENGLISH} "64-bit Windows is required."
LangString UnexpectedPath ${LANG_RUSSIAN} "Неожиданная папка удаления. Операция отменена."
LangString UnexpectedPath ${LANG_ENGLISH} "Unexpected uninstall folder. Operation cancelled."
LangString UninstallFailed ${LANG_RUSSIAN} "Некоторые файлы не удалось удалить. Закройте программы, использующие эту папку, и повторите удаление."
LangString UninstallFailed ${LANG_ENGLISH} "Some files could not be removed. Close applications using this folder and try again."
LangString ReplaceFailed ${LANG_RUSSIAN} "Не удалось заменить файлы прежней версии: их держит другая программа."
LangString ReplaceFailed ${LANG_ENGLISH} "Could not replace previous version files: another program is using them."

!macro CheckApp PREFIX
Function ${PREFIX}CheckApp
  System::Call 'kernel32::SetEnvironmentVariableW(w "CONSYSTO_SETUP_TARGET", w "$INSTDIR\${APP_EXE}") i.r0'
  ${If} $0 == 0
    MessageBox MB_ICONSTOP "$(ProcessCheckFailed)" /SD IDOK
    SetErrorLevel 20
    Abort
  ${EndIf}
  StrCpy $3 5
  ${If} $IsUpdate == 1
    StrCpy $3 30
  ${EndIf}
  StrCpy $2 0
check:
  nsExec::ExecToStack /TIMEOUT=30000 '"$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -EncodedCommand ${PROCESS_CHECK}'
  Pop $0
  Pop $1
  ${If} $0 == 10
  ${AndIf} $2 < $3
    IntOp $2 $2 + 1
    Sleep 1000
    Goto check
  ${EndIf}
  ${If} $0 == 10
  ${AndIf} $IsUpdate == 1
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$(CloseAppUpdate)" IDRETRY check
    SetErrorLevel 10
    Abort
  ${ElseIf} $0 == 10
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$(CloseApp)" /SD IDCANCEL IDRETRY check
    SetErrorLevel 10
    Abort
  ${ElseIf} $0 != 0
    MessageBox MB_ICONSTOP "$(ProcessCheckFailed)" /SD IDOK
    SetErrorLevel 20
    Abort
  ${EndIf}
FunctionEnd
!macroend
!insertmacro CheckApp ""
!insertmacro CheckApp "un."

Function .onInit
  SetShellVarContext current
  ${If} $INSTDIR == ""
    StrCpy $INSTDIR "$LOCALAPPDATA\Programs\Consysto Nesting"
  ${EndIf}
  StrCpy $IsUpdate 0
  ${GetParameters} $0
  ClearErrors
  ${GetOptions} $0 "/UPDATE" $1
  ${IfNot} ${Errors}
    StrCpy $IsUpdate 1
  ${EndIf}
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "$(RequiresX64)" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  Call CheckApp
FunctionEnd

Function MovePrevious
  RMDir /r "${OLD_DIR}"
  ${IfNot} ${FileExists} "$INSTDIR\*"
    Return
  ${EndIf}
  System::Call 'kernel32::GetTickCount() i.r0'
  StrCpy $PreviousDir "${OLD_DIR}\$0"
  CreateDirectory "$PreviousDir"
  FindFirst $0 $1 "$INSTDIR\*"
loop:
  StrCmp $1 "" done
  StrCmp $1 "." next
  StrCmp $1 ".." next
  StrCmp $1 ".old" next
  ClearErrors
  Rename "$INSTDIR\$1" "$PreviousDir\$1"
  ${If} ${Errors}
    FindClose $0
    Call RestorePrevious
    MessageBox MB_ICONSTOP "$(ReplaceFailed)" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
next:
  FindNext $0 $1
  Goto loop
done:
  FindClose $0
FunctionEnd

Function RestorePrevious
  ${If} $PreviousDir == ""
    Return
  ${EndIf}
  FindFirst $0 $1 "$PreviousDir\*"
loop:
  StrCmp $1 "" done
  StrCmp $1 "." next
  StrCmp $1 ".." next
  RMDir /r "$INSTDIR\$1"
  Delete "$INSTDIR\$1"
  Rename "$PreviousDir\$1" "$INSTDIR\$1"
next:
  FindNext $0 $1
  Goto loop
done:
  FindClose $0
  RMDir "$PreviousDir"
  StrCpy $PreviousDir ""
FunctionEnd

Function .onInstFailed
  Call RestorePrevious
FunctionEnd

Function .onInstSuccess
  RMDir /r "${OLD_DIR}"
  ${If} $IsUpdate == 1
    SetOutPath "$INSTDIR"
    Exec '"$INSTDIR\${APP_EXE}"'
  ${EndIf}
FunctionEnd

Section "$(AppSection)" AppSectionId
  SectionIn RO
  Call CheckApp
  Call MovePrevious
  SetOutPath "$INSTDIR"
  SetOverwrite on
  File /r "${PAYLOAD}\*"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateShortcut "$SMPROGRAMS\Consysto Nesting.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
  CreateShortcut "$SMPROGRAMS\$(HelpShortcut).lnk" "$INSTDIR\Help\$(HelpFile)"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayName" "Consysto Nesting"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "Publisher" "Consysto"
  WriteRegStr HKCU "${UNINSTALL_KEY}" "DisplayIcon" '$\"$INSTDIR\${APP_EXE}$\",0'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "EstimatedSize" ${ESTIMATED_SIZE}
  WriteRegStr HKCU "${UNINSTALL_KEY}" "UninstallString" '$\"$INSTDIR\Uninstall.exe$\"'
  WriteRegStr HKCU "${UNINSTALL_KEY}" "QuietUninstallString" '$\"$INSTDIR\Uninstall.exe$\" /S'
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINSTALL_KEY}" "NoRepair" 1
  WriteRegStr HKCU "${UNINSTALL_KEY}" "InstallerLanguage" "$LANGUAGE"
SectionEnd

Section "$(DesktopSection)" DesktopSectionId
  ${If} $IsUpdate == 1
  ${AndIfNot} ${FileExists} "$DESKTOP\Consysto Nesting.lnk"
    Return
  ${EndIf}
  CreateShortcut "$DESKTOP\Consysto Nesting.lnk" "$INSTDIR\${APP_EXE}" "" "$INSTDIR\${APP_EXE}" 0
SectionEnd

Function un.onInit
  SetShellVarContext current
  ReadRegStr $0 HKCU "${UNINSTALL_KEY}" "InstallerLanguage"
  ${If} $0 != ""
    StrCpy $LANGUAGE $0
  ${EndIf}
  ${IfNot} ${FileExists} "$INSTDIR\${APP_EXE}"
    MessageBox MB_ICONSTOP "$(UnexpectedPath)" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  Call un.CheckApp
FunctionEnd

Section "Uninstall"
  Call un.CheckApp
  StrCpy $4 0
  FindFirst $0 $1 "$INSTDIR\*"
loop:
  StrCmp $1 "" done
  StrCmp $1 "." next
  StrCmp $1 ".." next
  StrCmp $1 "Uninstall.exe" next
  ClearErrors
  IfFileExists "$INSTDIR\$1\*" 0 file
    RMDir /r "$INSTDIR\$1"
    Goto checked
file:
    Delete "$INSTDIR\$1"
checked:
  ${If} ${Errors}
    StrCpy $4 1
  ${EndIf}
next:
  FindNext $0 $1
  Goto loop
done:
  FindClose $0
  ${If} $4 != 0
    MessageBox MB_ICONSTOP "$(UninstallFailed)" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  Delete "$DESKTOP\Consysto Nesting.lnk"
  Delete "$SMPROGRAMS\Consysto Nesting.lnk"
  Delete "$SMPROGRAMS\Справка Consysto Nesting.lnk"
  Delete "$SMPROGRAMS\Consysto Nesting Help.lnk"
  DeleteRegKey HKCU "${UNINSTALL_KEY}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
