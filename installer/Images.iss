; =============================================================================
; Images — Inno Setup installer script
;
; Builds a single-file .exe installer that sits alongside the portable zip in
; every GitHub Release. Installs per-machine (Program Files) with admin elevation
; so upgrades can remove stale per-user installs and, when the user ticks the
; task, provision Windows OCR.
;
; Compile with Inno Setup 6.7.4 or newer (the check below stops an older compiler):
;   "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DMyAppVersion=0.2.35 installer\Images.iss
;
; The workflow passes the version on the command line. Default below matches
; src/Images/Images.csproj so a local test compile without /D still produces a
; sensibly-versioned installer.
; =============================================================================

#ifndef MyAppVersion
  #define MyAppVersion "0.2.35"
#endif

; Inno Setup 6.7.0 to 6.7.3 handed Setup's redirection guard to every program Setup started,
; Images included when the last page launches it, so that first run could fail to open some
; folders. 6.7.4 fixed that for a Setup that asks for elevation itself. A Setup started from an
; elevated prompt still passes the guard on, so that first run can refuse a junction until
; Images is restarted. Inno Setup 7.2.0 closes that case (V140-392 waits for its stable release).
#if Ver < EncodeVer(6, 7, 4)
  #error Images needs Inno Setup 6.7.4 or newer to build its installer. 6.7.0 to 6.7.3 pass Setup's redirection guard on to the app it launches.
#endif

#define MyAppName        "Images"
#define MyAppPublisher   "SysAdminDoc"
#define MyAppURL         "https://github.com/SysAdminDoc/Images"
#define MyAppExeName     "Images.exe"
#define MyAppDescription "Windows 7-style classic image viewer, reimagined in dark mode"
#define MyAppProgID      "Images.File"

; -----------------------------------------------------------------------------
; File types, one row each: ProgID|name in Explorer's Type column|icon|extensions
;
; Every extension the app opens belongs to exactly one row. ZIP, RAR and 7z are
; left out on purpose: Images can read them as books, but it isn't their app.
; Row 0 is the only type 0.2.32 and older had. Windows stores a default-app choice
; as the ProgID, so that key has to stay registered for those choices to survive.
; The icons come from scripts\New-FileTypeIcons.py.
; -----------------------------------------------------------------------------
#dim FileTypes[14]
#define FileTypes[0] "Images.File|Image|{app}\Images.exe,0|" + \
  ".bmp .dib .ico .cur .hdp .jxr .wdp .wbmp .tga .targa .pcx .dds .qoi .exr .hdr .pic .dpx " + \
  ".cin .sgi .rgb .rgba .bw .jp2 .j2k .j2c .jpc .jpf .jpx .jpm .jpt .jps .pgx .xcf .ora .kra " + \
  ".dcx .rle .otb .pcd .pcds .picon .pix .pwp .sfw .vicar .viff .vips .xv .six .sixel " + \
  ".farbfeld .ff .xpm .xbm .pbm .pgm .ppm .pnm .pam .pfm .miff .jng .dcm .dicom .fits .fit " + \
  ".fts .pict .pct .ras .sun .xwd .fax .g3 .g4 .emf .wmf .wpg"
#define FileTypes[1] "Images.JPEG|JPEG image|{app}\FileTypes\jpeg.ico|.jpg .jpeg .jfif .jpe .jif"
#define FileTypes[2] "Images.PNG|PNG image|{app}\FileTypes\png.ico|.png .apng"
#define FileTypes[3] "Images.GIF|GIF image|{app}\FileTypes\gif.ico|.gif"
#define FileTypes[4] "Images.WebP|WebP image|{app}\FileTypes\webp.ico|.webp"
#define FileTypes[5] "Images.HEIC|HEIC image|{app}\FileTypes\heic.ico|.heic .heif .hif"
#define FileTypes[6] "Images.AVIF|AVIF image|{app}\FileTypes\avif.ico|.avif"
#define FileTypes[7] "Images.JPEGXL|JPEG XL image|{app}\FileTypes\jxl.ico|.jxl"
#define FileTypes[8] "Images.TIFF|TIFF image|{app}\FileTypes\tiff.ico|.tif .tiff"
#define FileTypes[9] "Images.RAW|Camera RAW photo|{app}\FileTypes\raw.ico|" + \
  ".cr2 .cr3 .crw .nef .nrw .arw .srf .sr2 .dng .raf .rw2 .orf .pef .3fr .erf .mef .mrw " + \
  ".x3f .rwl .iiq .kdc .k25 .dcr .srw .mos .fff .gpr .bay .cap"
#define FileTypes[10] "Images.Photoshop|Photoshop image|{app}\FileTypes\psd.ico|.psd .psb"
#define FileTypes[11] "Images.SVG|SVG image|{app}\FileTypes\svg.ico|.svg .svgz"
#define FileTypes[12] "Images.Comic|Comic book archive|{app}\FileTypes\comic.ico|.cbz .cbr .cb7"
#define FileTypes[13] "Images.Document|PDF or PostScript document|{app}\FileTypes\document.ico|" + \
  ".pdf .pdfa .epdf .ps .ps2 .ps3 .eps .epsf .epsi .epi .ept .ept2 .ept3 .ai"

; Registered by 0.2.32 and older, although the decoder policy blocks them.
#define RetiredExtensions ".mng .mvg .msvg .tim"

; Helpers for walking the table.
#define Field(str Row, int Index) \
  Index == 0 ? Copy(Row, 1, Pos("|", Row + "|") - 1) : Field(Copy(Row, Pos("|", Row) + 1), Index - 1)
#define FirstWord(str Words) Copy(Words, 1, Pos(" ", Words + " ") - 1)
#define OtherWords(str Words) Copy(Words, Len(FirstWord(Words)) + 2)
#define Row 0
#define Rest ""

; Extensions that used to belong to the generic type and no longer do.
#define StaleExtensions RetiredExtensions
#for {Row = 1; Row < DimOf(FileTypes); Row++} \
  StaleExtensions = StaleExtensions + " " + Field(FileTypes[Row], 3)

[Setup]
; A stable AppId lets future installers auto-upgrade this one rather than
; installing a second copy side-by-side. Generated once with [guid]::NewGuid()
; for the first installer release and must never change.
AppId={{C6B0A2A4-4F3E-4F6B-8F9A-1A2B3C4D5E6F}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
AppCopyright=Copyright (c) 2026 {#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} installer
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}

DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} v{#MyAppVersion}

PrivilegesRequired=admin

; Modern 64-bit only. Anything < 1809 (17763) lacks several WIC and shell
; integration paths the app uses; the release itself is self-contained.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763

Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
; Only Images itself: Restart Manager finds Explorer's thumbnail surrogate holding the handler but
; can't close it, and a silent install then aborts. PrepareToInstall ends the surrogate instead.
CloseApplicationsFilter={#MyAppExeName}
RestartApplications=no
ChangesAssociations=yes

LicenseFile=..\LICENSE
SetupIconFile=..\src\Images\Resources\icon.ico
OutputDir=output
OutputBaseFilename=Images-v{#MyAppVersion}-setup-win-x64

; Keep the wizard clean — the portable zip is documented for users who want
; zero install, so the welcome page stays minimal.
DisableWelcomePage=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "fileassoc"; Description: "Add to ""Open with"" menu for supported image, design, RAW, comic, and document formats"; GroupDescription: "File associations:"; Flags: unchecked
; Off by default, so a default install makes no network request. Silent installs
; opt in with /MERGETASKS="windowsocr".
Name: "windowsocr"; Description: "Download Windows OCR language data from Windows Update (needs internet)"; GroupDescription: "Optional downloads:"; Flags: unchecked
; Off by default. Claims only the formats nothing else on the PC previews (PSD, and RAW, JPEG XL or
; AVIF when Windows has no codec for them); unticking it on a reinstall takes them back.
Name: "explorerthumbnails"; Description: "Show Images thumbnails in Explorer for formats Windows can't preview, such as PSD"; GroupDescription: "Explorer:"; Flags: unchecked
; Off by default. Adds the batch window to the right-click menu of photo files; unticking it on a
; reinstall takes it back.
Name: "batchverb"; Description: "Add ""Convert or resize with Images"" to Explorer's right-click menu for photos"; GroupDescription: "Explorer:"; Flags: unchecked

[Files]
; ..\publish is the self-contained dotnet publish output the workflow generates
; right before invoking ISCC. A local compile needs to run
; `dotnet publish ... --self-contained true -o publish` from the repo root first.
; portable.txt is what makes the ZIP keep its data beside the exe, so the installed app never
; gets it, and never gets a Data folder a test run left in publish either.
Source: "..\publish\*"; DestDir: "{app}"; Excludes: "Images.ThumbnailProvider.dll,\portable.txt,\Data,\LICENSE,\NOTICE,\THIRD-PARTY-NOTICES.txt"; Flags: ignoreversion recursesubdirs createallsubdirs
; The licence and the notices are named one by one, so the installer can't be built from a publish
; folder that lacks any of them.
Source: "..\publish\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\NOTICE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
; When the thumbnail surrogate can't be closed, an upgrade replaces the handler, and an uninstall
; removes it, at the next restart.
; An upgrade installs over the old version, so a file a release stops shipping stays behind until
; it gets an [InstallDelete] entry.
Source: "..\publish\Images.ThumbnailProvider.dll"; DestDir: "{app}"; Flags: ignoreversion restartreplace uninsrestartdelete
Source: "Install-OcrCapability.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; -----------------------------------------------------------------------------
; File association strategy — non-destructive.
;
; Each file type gets a ProgID, and each extension lists its ProgID in the
; "OpenWithProgids" subkey. This makes Images appear in the "Open with" menu
; and in Settings > Default Apps without overwriting whatever the user
; currently has as the default for that extension. Same pattern Photoshop,
; GIMP, and IrfanView use.
;
; Uninstall takes back every key and value written here. Keys other apps share
; are only deleted once they are empty.
; -----------------------------------------------------------------------------

Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\Classes\Applications\{#MyAppExeName}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Check: ShouldInstallFileAssociations

; Registered Applications — surfaces Images in Settings > Default Apps. The
; user can then pick it as the default per-extension without us touching that
; choice ourselves.
Root: HKA; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: "Software\{#MyAppName}\Capabilities"; Flags: uninsdeletevalue; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\{#MyAppName}"; Flags: uninsdeletekeyifempty; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\{#MyAppName}\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{#MyAppName}"; Flags: uninsdeletekey; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\{#MyAppName}\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "{#MyAppDescription}"; Check: ShouldInstallFileAssociations

#sub RegisterExtension
  #define Ext FirstWord(Rest)
Root: HKA; Subkey: "Software\Classes\{#Ext}"; Flags: uninsdeletekeyifempty; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\Classes\{#Ext}\OpenWithProgids"; ValueType: string; ValueName: "{#ProgID}"; ValueData: ""; Flags: uninsdeletevalue uninsdeletekeyifempty; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\{#MyAppName}\Capabilities\FileAssociations"; ValueType: string; ValueName: "{#Ext}"; ValueData: "{#ProgID}"; Check: ShouldInstallFileAssociations
#endsub

#sub RegisterFileType
  #define public ProgID Field(FileTypes[Row], 0)
  #define TypeName Field(FileTypes[Row], 1)
  #define TypeIcon Field(FileTypes[Row], 2)
Root: HKA; Subkey: "Software\Classes\{#ProgID}"; ValueType: string; ValueName: ""; ValueData: "{#TypeName}"; Flags: uninsdeletekey; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\Classes\{#ProgID}\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{#TypeIcon}"; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\Classes\{#ProgID}\shell\open"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{#MyAppName}"; Check: ShouldInstallFileAssociations
Root: HKA; Subkey: "Software\Classes\{#ProgID}\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Check: ShouldInstallFileAssociations
  #for {Rest = Field(FileTypes[Row], 3); Rest != ""; Rest = OtherWords(Rest)} RegisterExtension
#endsub

#for {Row = 0; Row < DimOf(FileTypes); Row++} RegisterFileType

; Without this an upgraded PC would list Images twice for these extensions.
#sub ForgetGenericType
  #define Ext FirstWord(Rest)
Root: HKA; Subkey: "Software\Classes\{#Ext}\OpenWithProgids"; ValueType: none; ValueName: "{#MyAppProgID}"; Flags: deletevalue; Check: ShouldInstallFileAssociations
#endsub

#for {Rest = StaleExtensions; Rest != ""; Rest = OtherWords(Rest)} ForgetGenericType

; V140-233: "Convert or resize with Images" on photo files, whatever app opens them. SystemFileAssociations
; applies to the extension itself, so another app's default choice is left alone. Explorer runs a command
; verb once per selected file; Player raises the limit on how many files show the entry from 15 to 100,
; and the launches gather in one batch window (BatchLaunch). Comic archives and documents are left out.
#sub RegisterBatchVerb
  #define Ext FirstWord(Rest)
  #define BatchKey "Software\Classes\SystemFileAssociations\" + Ext + "\shell\Images.Batch"
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\{#Ext}"; Flags: uninsdeletekeyifempty; Tasks: batchverb
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\{#Ext}\shell"; Flags: uninsdeletekeyifempty; Tasks: batchverb
Root: HKA; Subkey: "{#BatchKey}"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Convert or resize with Images"; Flags: uninsdeletekey; Tasks: batchverb
Root: HKA; Subkey: "{#BatchKey}"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: batchverb
Root: HKA; Subkey: "{#BatchKey}"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"; Tasks: batchverb
Root: HKA; Subkey: "{#BatchKey}\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --batch ""%1"""; Tasks: batchverb
Root: HKA; Subkey: "{#BatchKey}"; ValueType: none; Flags: deletekey; Tasks: not batchverb
#endsub

#sub RegisterBatchType
  #for {Rest = Field(FileTypes[Row], 3); Rest != ""; Rest = OtherWords(Rest)} RegisterBatchVerb
#endsub

#for {Row = 0; Row < 12; Row++} RegisterBatchType

[Run]
; The Explorer thumbnail handler registers itself machine-wide for the formats it finds unclaimed,
; and unregistering removes only the keys that still point at it.
Filename: "{sys}\regsvr32.exe"; Parameters: "/s /n /i:machine ""{app}\Images.ThumbnailProvider.dll"""; Flags: runhidden waituntilterminated; Tasks: explorerthumbnails
Filename: "{sys}\regsvr32.exe"; Parameters: "/s /u /n /i:machine ""{app}\Images.ThumbnailProvider.dll"""; Flags: runhidden waituntilterminated; Tasks: not explorerthumbnails
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{sys}\regsvr32.exe"; Parameters: "/s /u /n /i:machine ""{app}\Images.ThumbnailProvider.dll"""; Flags: runhidden waituntilterminated; RunOnceId: "UnregisterThumbnailProvider"
; The sandbox profiles Windows keeps for each AppContainer Images ran a tool in, and their folder access.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--remove-sandboxes"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveSandboxProfiles"

[UninstallDelete]
Type: files; Name: "{app}\Images-OCR-capability.log"
Type: dirifempty; Name: "{app}"

[Code]
var
  CarryFileAssociations: Boolean;
  OcrFailureMessage: String;
  OcrTaskReset: Boolean;

// Explorer's thumbnail surrogate (COM Surrogate) holds the handler while thumbnails show, so an
// upgrade could only replace it at the next restart, and the old handler then talked to the new
// decoder and registered its older list of formats. Ending the surrogates that have it loaded lets
// the upgrade replace it now. Explorer starts a new one for the next thumbnail.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\taskkill.exe'),
    '/F /FI "IMAGENAME eq dllhost.exe" /FI "MODULES eq Images.ThumbnailProvider.dll"',
    '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function IsImagesProgId(ProgId: String): Boolean;
begin
  Result := False;
#sub MatchProgId
  if CompareText(ProgId, '{#Field(FileTypes[Row], 0)}') = 0 then Result := True;
#endsub
#for {Row = 0; Row < DimOf(FileTypes); Row++} MatchProgId
end;

function HasImagesOpenWithEntry(RootKey: Integer; Extension: String): Boolean;
var
  ProgIds: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if RegGetValueNames(RootKey, 'Software\Classes\' + Extension + '\OpenWithProgids', ProgIds) then
  begin
    for I := 0 to GetArrayLength(ProgIds) - 1 do
    begin
      if IsImagesProgId(ProgIds[I]) then
      begin
        Result := True;
      end;
    end;
  end;
end;

function IsImagesDefaultFor(RootKey: Integer; Extension: String): Boolean;
var
  ProgId: String;
begin
  Result :=
    RegQueryStringValue(RootKey, 'Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\' + Extension + '\UserChoice', 'ProgId', ProgId) and
    IsImagesProgId(ProgId);
end;

function IsImagesAssociatedInRoot(RootKey: Integer): Boolean;
begin
  Result :=
    RegValueExists(RootKey, 'Software\RegisteredApplications', '{#MyAppName}') or
    RegKeyExists(RootKey, 'Software\Classes\{#MyAppProgID}') or
    HasImagesOpenWithEntry(RootKey, '.jpg') or
    HasImagesOpenWithEntry(RootKey, '.jpeg') or
    HasImagesOpenWithEntry(RootKey, '.png') or
    HasImagesOpenWithEntry(RootKey, '.gif') or
    HasImagesOpenWithEntry(RootKey, '.webp') or
    HasImagesOpenWithEntry(RootKey, '.tif') or
    HasImagesOpenWithEntry(RootKey, '.tiff') or
    HasImagesOpenWithEntry(RootKey, '.bmp') or
    IsImagesDefaultFor(RootKey, '.jpg') or
    IsImagesDefaultFor(RootKey, '.png');
end;

function ShouldInstallFileAssociations: Boolean;
begin
  Result := CarryFileAssociations or WizardIsTaskSelected('fileassoc');
end;

function ExtractExeFromCommand(Command: String): String;
var
  EndQuote: Integer;
  ExePos: Integer;
  Tail: String;
begin
  Result := '';
  Command := Trim(Command);
  if Command = '' then
  begin
    Exit;
  end;

  if Copy(Command, 1, 1) = '"' then
  begin
    Tail := Copy(Command, 2, Length(Command) - 1);
    EndQuote := Pos('"', Tail);
    if EndQuote > 0 then
    begin
      Result := Copy(Tail, 1, EndQuote - 1);
    end;
  end
  else
  begin
    ExePos := Pos('.exe', Lowercase(Command));
    if ExePos > 0 then
    begin
      Result := Copy(Command, 1, ExePos + 3);
    end;
  end;
end;

function StartsWithPath(Path: String; Prefix: String): Boolean;
begin
  Path := AddBackslash(Lowercase(Path));
  Prefix := AddBackslash(Lowercase(Prefix));
  Result := Copy(Path, 1, Length(Prefix)) = Prefix;
end;

function IsTrustedMachineUninstaller(UninstallerPath: String): Boolean;
var
  FileName: String;
begin
  FileName := Lowercase(ExtractFileName(UninstallerPath));
  Result :=
    FileExists(UninstallerPath) and
    (Copy(FileName, 1, 5) = 'unins') and
    (StartsWithPath(UninstallerPath, ExpandConstant('{pf}\{#MyAppName}')) or
     StartsWithPath(UninstallerPath, ExpandConstant('{pf32}\{#MyAppName}')));
end;

function RunMachineUninstallerFromKey(RootKey: Integer; SubkeyName: String): Boolean;
var
  UninstallCommand: String;
  UninstallerPath: String;
  ResultCode: Integer;
begin
  Result := True;

  if not RegQueryStringValue(RootKey, SubkeyName, 'UninstallString', UninstallCommand) then
  begin
    Exit;
  end;

  UninstallerPath := ExtractExeFromCommand(UninstallCommand);
  if not IsTrustedMachineUninstaller(UninstallerPath) then
  begin
    Log('Refusing to run untrusted Images uninstall command: ' + UninstallCommand);
    Result := False;
    Exit;
  end;

  Log('Uninstalling existing machine-wide Images install: ' + UninstallerPath);
  if not Exec(UninstallerPath, '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('Failed to launch existing Images uninstaller.');
    Result := False;
    Exit;
  end;

  if ResultCode <> 0 then
  begin
    Log('Existing Images uninstaller failed with exit code ' + IntToStr(ResultCode) + '.');
    Result := False;
  end;
end;

procedure RemovePerUserInstallShadow;
var
  UserInstallDir: String;
begin
  UserInstallDir := ExpandConstant('{localappdata}\Programs\{#MyAppName}');
  if DirExists(UserInstallDir) then
  begin
    Log('Removing stale per-user Images install directory: ' + UserInstallDir);
    DelTree(UserInstallDir, True, True, True);
  end;

  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{C6B0A2A4-4F3E-4F6B-8F9A-1A2B3C4D5E6F}_is1');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\{#MyAppProgID}');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Applications\{#MyAppExeName}');
  RegDeleteKeyIncludingSubkeys(HKCU, 'Software\{#MyAppName}\Capabilities');
  RegDeleteValue(HKCU, 'Software\RegisteredApplications', '{#MyAppName}');
#sub ForgetPerUserType
  RegDeleteValue(HKCU, 'Software\Classes\{#FirstWord(Rest)}\OpenWithProgids', '{#MyAppProgID}');
#endsub
#for {Rest = StaleExtensions + " " + Field(FileTypes[0], 3); Rest != ""; Rest = OtherWords(Rest)} ForgetPerUserType
  DeleteFile(ExpandConstant('{userprograms}\{#MyAppName}\{#MyAppName}.lnk'));
  DeleteFile(ExpandConstant('{userprograms}\{#MyAppName}\{cm:UninstallProgram,{#MyAppName}}.lnk'));
  DelTree(ExpandConstant('{userprograms}\{#MyAppName}'), True, True, True);
end;

function InitializeSetup: Boolean;
begin
  CarryFileAssociations := IsImagesAssociatedInRoot(HKCU) or IsImagesAssociatedInRoot(HKLM);
  Result := True;
end;

// Runs at ssInstall, once Setup is past its files-in-use page and about to copy, so canceling
// before then leaves the old version working. An upgrade into the same folder installs over it:
// Setup replaces each file, adds to the same uninstall log, and swaps an in-use thumbnail handler
// at the next restart. Running the old uninstaller first would queue that handler for deletion at
// restart, at the path the new one lands on. Only a copy in another folder is uninstalled.
procedure RemoveOldCopies;
var
  PreviousDir: String;
begin
  if RegQueryStringValue(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{C6B0A2A4-4F3E-4F6B-8F9A-1A2B3C4D5E6F}_is1', 'Inno Setup: App Path', PreviousDir) and
     (CompareText(RemoveBackslashUnlessRoot(PreviousDir), RemoveBackslashUnlessRoot(ExpandConstant('{app}'))) <> 0) then
  begin
    if not RunMachineUninstallerFromKey(HKLM, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{C6B0A2A4-4F3E-4F6B-8F9A-1A2B3C4D5E6F}_is1') then
      Log('The earlier copy in ' + PreviousDir + ' stays; its uninstaller did not finish.');
  end;

  RemovePerUserInstallShadow;
end;

// True when /TASKS= or /MERGETASKS= on the command line selects the task. A later "!name"
// in the same list turns it off again, the way Setup reads the list.
function CommandLineNamesTask(Name: String): Boolean;
var
  I, Comma: Integer;
  Param, Value, Item: String;
begin
  Result := False;
  Name := Uppercase(Name);
  for I := 1 to ParamCount do
  begin
    Param := Uppercase(ParamStr(I));
    Value := '';
    if Pos('/TASKS=', Param) = 1 then
      Value := Copy(Param, Length('/TASKS=') + 1, Length(Param))
    else if Pos('/MERGETASKS=', Param) = 1 then
      Value := Copy(Param, Length('/MERGETASKS=') + 1, Length(Param));
    StringChangeEx(Value, '"', '', True);
    while Value <> '' do
    begin
      Comma := Pos(',', Value);
      if Comma = 0 then
        Comma := Length(Value) + 1;
      Item := Trim(Copy(Value, 1, Comma - 1));
      Delete(Value, 1, Comma);
      if (Item = Name) or (Item = '*' + Name) then
        Result := True
      else if Item = '!' + Name then
        Result := False;
    end;
  end;
end;

procedure InstallOcrCapability;
var
  ResultCode: Integer;
  PowerShellPath: String;
  ScriptPath: String;
  LogPath: String;
  Parameters: String;
begin
  if not WizardIsTaskSelected('windowsocr') then
  begin
    Log('Skipping Windows OCR optional capability install because the windowsocr task was not selected.');
    Exit;
  end;

  // UsePreviousTasks restores a tick from an earlier install, and a silent upgrade has nobody
  // to see it. The download runs only when this command line asks for it.
  if WizardSilent and not CommandLineNamesTask('windowsocr') then
  begin
    Log('Skipping Windows OCR optional capability install because a silent install did not name the windowsocr task in /TASKS or /MERGETASKS.');
    Exit;
  end;

  if Pos('/SKIPOCR', Uppercase(GetCmdTail)) > 0 then
  begin
    Log('Skipping Windows OCR optional capability install because /SKIPOCR was supplied.');
    Exit;
  end;

  if not IsAdminInstallMode then
  begin
    Log('Skipping Windows OCR optional capability install because this is a non-administrative install.');
    Exit;
  end;

  PowerShellPath := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
  ScriptPath := ExpandConstant('{tmp}\Install-OcrCapability.ps1');
  LogPath := ExpandConstant('{app}\Images-OCR-capability.log');
  Parameters := '-NoProfile -ExecutionPolicy RemoteSigned -File "' + ScriptPath + '" -LogPath "' + LogPath + '"';

  // OCR is an extra. Its failure is logged and shown on the last page, and
  // setup still finishes with the app installed.
  Log('Installing Windows OCR optional capability.');
  if not Exec(PowerShellPath, Parameters, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log('Windows OCR optional capability installer could not start: ' + SysErrorMessage(ResultCode));
    OcrFailureMessage := 'Windows OCR language data was not installed, because PowerShell could not start. Images works without it. You can add an OCR language later in Windows Settings > Time & language > Language & region.';
    Exit;
  end;

  if ResultCode = 2 then
  begin
    Log('Windows OCR optional capability installation reached its time limit. See ' + LogPath + ' for details.');
    OcrFailureMessage := 'Windows did not finish adding OCR language data within 15 minutes, so setup stopped waiting. Images works without it, and Windows may still finish the download in the background. You can also add an OCR language later in Windows Settings > Time & language > Language & region.';
    Exit;
  end;

  if ResultCode <> 0 then
  begin
    Log('Windows OCR optional capability installation failed with exit code ' + IntToStr(ResultCode) + '. See ' + LogPath + ' for details.');
    OcrFailureMessage := 'Windows OCR language data could not be downloaded from Windows Update. Images works without it. The reason is in ' + LogPath + ', and you can add an OCR language later in Windows Settings > Time & language > Language & region.';
    Exit;
  end;

  Log('Windows OCR optional capability is installed.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
  begin
    RemoveOldCopies;
  end;

  if CurStep = ssPostInstall then
  begin
    InstallOcrCapability;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  // UsePreviousTasks would tick the OCR download again on an upgrade. It has to be asked for
  // each time, so the box starts unticked unless this command line names it.
  if (CurPageID = wpSelectTasks) and not OcrTaskReset then
  begin
    OcrTaskReset := True;
    if not CommandLineNamesTask('windowsocr') then
      WizardSelectTasks('!windowsocr');
  end;

  if (CurPageID = wpFinished) and (OcrFailureMessage <> '') then
  begin
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 + OcrFailureMessage;
  end;
end;
