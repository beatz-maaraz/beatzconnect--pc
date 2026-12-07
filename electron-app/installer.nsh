; ============================================================
;  BeatzConnect NSIS Custom Installation Script
;  - Per-user installation (no admin prompt required)
;  - Auto-start backend at Windows boot/login via HKCU Run key
;  - Silent background execution with nsExec (NO black terminal windows)
;  - Smooth progress bar without hanging or resets
;  - Complete lifecycle cleanup on uninstall
; ============================================================

!macro customInstall
  DetailPrint "[Phase 1] Verifying BeatzConnect Backend deployment..."
  IfFileExists "$INSTDIR\resources\backend\BeatzConnect.exe" backendFound backendNotFound

backendFound:
  DetailPrint "[Phase 2] Registering BeatzConnect Backend auto-start at login (HKCU Run)..."
  WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "BeatzConnectBackend" '"$INSTDIR\resources\backend\BeatzConnect.exe"'

  DetailPrint "[Phase 3] Configuring Windows Firewall rule silently..."
  ; Use nsExec::Exec to execute netsh silently in the background with NO black terminal window
  nsExec::Exec 'netsh advfirewall firewall add rule name="BeatzConnect" dir=in action=allow program="$INSTDIR\resources\backend\BeatzConnect.exe" enable=yes profile=private'

  DetailPrint "[Phase 4] Starting BeatzConnect background service..."
  ; Launch the backend silently without blocking installer
  Exec '"$INSTDIR\resources\backend\BeatzConnect.exe"'
  Goto installDone

backendNotFound:
  DetailPrint "[WARNING] BeatzConnect.exe was not located in resources\backend."

installDone:
  DetailPrint "[SUCCESS] BeatzConnect installation complete."
!macroend

!macro customUnInit
  ; Terminate backend silently before uninstaller deletes locked binaries (NO black window)
  nsExec::Exec 'taskkill /F /IM BeatzConnect.exe /T'
!macroend

!macro customUnInstall
  DetailPrint "[Phase 1] Terminating running BeatzConnect backend processes..."
  nsExec::Exec 'taskkill /F /IM BeatzConnect.exe /T'

  DetailPrint "[Phase 2] Removing BeatzConnectBackend HKCU Run auto-start registry entry..."
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "BeatzConnectBackend"
  DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "BeatzConnect"

  DetailPrint "[Phase 3] Removing Windows Firewall rules silently..."
  nsExec::Exec 'netsh advfirewall firewall delete rule name="BeatzConnect"'
  nsExec::Exec 'netsh advfirewall firewall delete rule name="BeatzConnect Backend"'
  nsExec::Exec 'netsh advfirewall firewall delete rule name="BeatzConnect LAN Port"'
  nsExec::Exec 'netsh advfirewall firewall delete rule name="BeatzConnect Discovery UDP Port"'
  nsExec::Exec 'netsh advfirewall firewall delete rule name="BeatzConnect IPC Port"'

  DetailPrint "[Phase 4] Cleaning up shortcuts..."
  Delete "$SMSTARTUP\BeatzConnect.lnk"
  Delete "$SMSTARTUP\Beatz Control.lnk"

  DetailPrint "[SUCCESS] BeatzConnect uninstallation complete."
!macroend
