; ランタイム同梱の画像ビューア用インストーラー
; 画面に出す名前は、インストール時の言語に合わせて {cm:AppDisplayName}（アニメーション画像ビューアー / Animated Image Viewer）を使います。
; RegisteredName は RegisteredApplications の値の名前で、画面に出ない識別子です。1.8 以前の登録を引き継ぐため変えません。
#define RegisteredName "Image Viewer"
#define MyAppVersion "1.9.1.0"
#define BuildOutput "..\dist\ImageViewer-win-x64"

[Setup]
AppId={{13885F59-B99D-4C94-8F0F-358B90783059}
AppName={cm:AppDisplayName}
AppVersion={#MyAppVersion}
AppVerName={cm:AppDisplayName} {#MyAppVersion}
AppPublisher=Ringoacid
DefaultDirName={localappdata}\Programs\ImageViewer
DefaultGroupName={cm:AppDisplayName}
; 1.8 以前は「Image Viewer」フォルダーに入れていました。前のフォルダーを引き継がず、新しい名前のフォルダーを作ります。
UsePreviousGroup=no
DisableProgramGroupPage=yes
LicenseFile=..\ImageViewer\LICENSE
InfoAfterFile=..\ImageViewer\ThirdPartyNotices.md
OutputDir=output
OutputBaseFilename=ImageViewerSetup_{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
SetupIconFile=..\ImageViewer\Assets\app.ico
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
PrivilegesRequired=lowest
MinVersion=10.0
UninstallDisplayName={cm:AppDisplayName}
UninstallDisplayIcon={app}\ImageViewer.exe,0
ChangesAssociations=yes

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#BuildOutput}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; 1.8 以前の名前（Image Viewer）のショートカットを、更新のときに消します。
Type: files; Name: "{userprograms}\Image Viewer\Image Viewer.lnk"
Type: dirifempty; Name: "{userprograms}\Image Viewer"
Type: files; Name: "{autodesktop}\Image Viewer.lnk"

[UninstallDelete]
; 文字認識を使った場合にダウンロードしたファイル（モデルにより約42MB〜約1GB）です。設定ファイルは残します。
Type: filesandordirs; Name: "{localappdata}\ImageViewer\ocr"

[Icons]
Name: "{group}\{cm:AppDisplayName}"; Filename: "{app}\ImageViewer.exe"
Name: "{autodesktop}\{cm:AppDisplayName}"; Filename: "{app}\ImageViewer.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\ImageViewer.exe"; Description: "{cm:LaunchProgram,{cm:AppDisplayName}}"; Flags: nowait postinstall skipifsilent
Filename: "{code:GetDefaultAppsUri}"; Description: "{cm:OpenDefaultApps}"; Flags: shellexec postinstall skipifsilent unchecked

[CustomMessages]
japanese.AppDisplayName=アニメーション画像ビューアー
english.AppDisplayName=Animated Image Viewer
japanese.OpenDefaultApps=画像の関連付けを Windows の「既定のアプリ」で設定する
english.OpenDefaultApps=Choose image associations in Windows Default apps
japanese.AssociationsTitle=画像ファイルの関連付け
english.AssociationsTitle=Image file associations
japanese.AssociationsDescription=アニメーション画像ビューアーで開く画像形式を選んでください。
english.AssociationsDescription=Choose which image types to open with Animated Image Viewer.
japanese.AssociationsPrompt=チェックした拡張子の既定のアプリを、インストール時にアニメーション画像ビューアーへ変更します。必要に応じてWindowsの設定画面が開き、自動で操作されます。
english.AssociationsPrompt=Setup will make Animated Image Viewer the default app for checked extensions. Windows Settings may open and be operated automatically.
japanese.AssociationsSelectAll=すべて選択(&A)
english.AssociationsSelectAll=Select &all
japanese.AssociationsClearAll=すべて解除(&C)
english.AssociationsClearAll=&Clear all
japanese.AssociationsNone=既定のアプリを変更しない
english.AssociationsNone=Keep current default apps
japanese.AssociationsFailed=次の形式をアニメーション画像ビューアーに関連付けできませんでした。インストール完了画面からWindowsの「既定のアプリ」を開いて設定できます。
english.AssociationsFailed=Some selected types could not be assigned to Animated Image Viewer. You can open Windows Default apps from the final setup page.
japanese.AssociationsLaunchFailed=関連付け処理を起動できませんでした。
english.AssociationsLaunchFailed=The association helper could not be started.

[Registry]
; 全形式を候補として登録します。選択された形式の既定変更は配置後の補助処理で行います。
; このセクションでは既存の拡張子既定値と UserChoice を変更しません。
Root: HKCU; Subkey: "Software\Classes\ImageViewer.Image"; ValueType: string; ValueName: ""; ValueData: "{cm:AppDisplayName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\ImageViewer.Image\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\ImageViewer.exe"",0"
Root: HKCU; Subkey: "Software\Classes\ImageViewer.Image\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\ImageViewer.exe"" ""%1"""
Root: HKCU; Subkey: "Software\Classes\ImageViewer.Image\Application"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{cm:AppDisplayName}"
Root: HKCU; Subkey: "Software\Classes\ImageViewer.Image\Application"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "アニメーション GIF / WebP のコマ送りができる Windows 用画像ビューアー"
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe"; ValueType: string; ValueName: "FriendlyAppName"; ValueData: "{cm:AppDisplayName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\ImageViewer.exe"",0"
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\ImageViewer.exe"" ""%1"""
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "{cm:AppDisplayName}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "アニメーション GIF / WebP のシークとコマ送り、大きな画像の高速表示、文字の読み取りができる Windows 用画像ビューアー"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities"; ValueType: string; ValueName: "ApplicationIcon"; ValueData: """{app}\ImageViewer.exe"",0"
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "{#RegisteredName}"; ValueData: "Software\ImageViewer\Capabilities"; Flags: uninsdeletevalue
; 常駐の設定をオンにすると、アプリがサインイン時の自動起動を登録します。インストール時には作らず、アンインストール時に削除だけします。
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "ImageViewer"; Flags: uninsdeletevalue dontcreatekey

; 拡張子ごとに、このアプリの値だけをアンインストール時に削除します。
Root: HKCU; Subkey: "Software\Classes\.jpg\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.jpeg\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.jpe\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.png\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.bmp\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.dib\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.gif\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.tiff\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.tif\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.webp\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.jp2\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.pbm\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.pgm\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.ppm\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.pxm\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.pnm\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.pfm\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.sr\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.ras\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.hdr\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\.pic\OpenWithProgids"; ValueType: string; ValueName: "ImageViewer.Image"; ValueData: ""; Flags: uninsdeletevalue

; Windows の「プログラムから開く」に表示する対応形式です。
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".jpg"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".jpeg"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".jpe"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".png"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".bmp"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".dib"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".gif"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".tiff"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".tif"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".webp"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".jp2"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".pbm"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".pgm"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".ppm"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".pxm"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".pnm"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".pfm"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".sr"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".ras"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".hdr"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\Applications\ImageViewer.exe\SupportedTypes"; ValueType: string; ValueName: ".pic"; ValueData: ""

; Windows の「既定のアプリ」で選択できる対応形式です。
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".jpg"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".jpeg"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".jpe"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".png"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".bmp"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".dib"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".gif"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".tiff"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".tif"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".webp"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".jp2"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pbm"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pgm"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ppm"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pxm"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pnm"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pfm"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".sr"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".ras"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".hdr"; ValueData: "ImageViewer.Image"
Root: HKCU; Subkey: "Software\ImageViewer\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pic"; ValueData: "ImageViewer.Image"

[Code]
var
  AssociationPage: TInputOptionWizardPage;
  AssociationExtensions: TStringList;
  AssociationFailures: Boolean;

function ReplaceText(Value, OldText, NewText: String): String;
begin
  Result := Value;
  StringChangeEx(Result, OldText, NewText, True);
end;

function SelectedAssociations(): String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to AssociationExtensions.Count - 1 do
    if AssociationPage.Values[I] then
    begin
      if Result <> '' then Result := Result + ',';
      Result := Result + AssociationExtensions[I];
    end;
end;

procedure SelectAllAssociations(Sender: TObject);
var
  I: Integer;
begin
  for I := 0 to AssociationExtensions.Count - 1 do
    AssociationPage.Values[I] := True;
end;

procedure ClearAllAssociations(Sender: TObject);
var
  I: Integer;
begin
  for I := 0 to AssociationExtensions.Count - 1 do
    AssociationPage.Values[I] := False;
end;

procedure InitializeWizard();
var
  I: Integer;
  SelectButton, ClearButton: TNewButton;
begin
  AssociationExtensions := TStringList.Create;
  // DirectoryImageCatalog.Extensions と同じ一覧です。静的検証で一致を確認します。
  AssociationExtensions.Text := ReplaceText(
    '.jpg|.jpeg|.jpe|.png|.bmp|.dib|.gif|.tiff|.tif|.webp|.jp2|.pbm|.pgm|.ppm|.pxm|.pnm|.pfm|.sr|.ras|.hdr|.pic',
    '|', #13#10);
  AssociationPage := CreateInputOptionPage(wpSelectTasks,
    CustomMessage('AssociationsTitle'), CustomMessage('AssociationsDescription'),
    CustomMessage('AssociationsPrompt'), False, True);
  for I := 0 to AssociationExtensions.Count - 1 do
  begin
    AssociationPage.Add(AssociationExtensions[I]);
    AssociationPage.Values[I] := False;
  end;
  // ネイティブのチェックリストは矢印キーとSpaceでも操作できます。
  AssociationPage.CheckListBox.Height := AssociationPage.CheckListBox.Height - ScaleY(38);
  SelectButton := TNewButton.Create(WizardForm);
  SelectButton.Parent := AssociationPage.Surface;
  SelectButton.Left := 0;
  SelectButton.Top := AssociationPage.CheckListBox.Top + AssociationPage.CheckListBox.Height + ScaleY(8);
  SelectButton.Width := ScaleX(132);
  SelectButton.Height := ScaleY(25);
  SelectButton.Caption := CustomMessage('AssociationsSelectAll');
  SelectButton.OnClick := @SelectAllAssociations;
  ClearButton := TNewButton.Create(WizardForm);
  ClearButton.Parent := AssociationPage.Surface;
  ClearButton.Left := SelectButton.Left + SelectButton.Width + ScaleX(8);
  ClearButton.Top := SelectButton.Top;
  ClearButton.Width := ScaleX(132);
  ClearButton.Height := SelectButton.Height;
  ClearButton.Caption := CustomMessage('AssociationsClearAll');
  ClearButton.OnClick := @ClearAllAssociations;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo,
  MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Selected: String;
begin
  Result := MemoDirInfo;
  if MemoGroupInfo <> '' then Result := Result + NewLine + NewLine + MemoGroupInfo;
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
  Selected := SelectedAssociations();
  if Selected = '' then Selected := CustomMessage('AssociationsNone');
  Result := Result + NewLine + NewLine + CustomMessage('AssociationsTitle') + ':' +
    NewLine + Space + ReplaceText(Selected, ',', ', ');
end;

// 1.9.0 以前は、開けない .exr も候補に登録していました。更新のときに、このアプリが登録した値だけを消します。
procedure RemoveUnsupportedAssociations();
begin
  RegDeleteValue(HKCU, 'Software\Classes\.exr\OpenWithProgids', 'ImageViewer.Image');
  RegDeleteValue(HKCU, 'Software\Classes\Applications\ImageViewer.exe\SupportedTypes', '.exr');
  RegDeleteValue(HKCU, 'Software\ImageViewer\Capabilities\FileAssociations', '.exr');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Selected, ReportPath, FailureDetails: String;
  ReportData: AnsiString;
  ExitCode: Integer;
begin
  if CurStep = ssInstall then RemoveUnsupportedAssociations();
  if CurStep <> ssPostInstall then Exit;
  // サイレント実行では画面で選択できないため、既定のアプリは変更しません。
  if WizardSilent then Exit;
  Selected := SelectedAssociations();
  if Selected = '' then Exit;
  ReportPath := ExpandConstant('{tmp}\ImageViewer-associations.txt');
  FailureDetails := ReplaceText(Selected, ',', ', ');
  if not Exec(ExpandConstant('{app}\ImageViewer.exe'),
    '--set-default-associations "' + Selected + '" --automate-settings --association-report "' + ReportPath + '"',
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ExitCode) then
  begin
    AssociationFailures := True;
    FailureDetails := CustomMessage('AssociationsLaunchFailed');
  end
  else
  begin
    AssociationFailures := ExitCode <> 0;
    if LoadStringFromFile(ReportPath, ReportData) then
    begin
      if Trim(Utf8Decode(ReportData)) <> '' then
      begin
        FailureDetails := Utf8Decode(ReportData);
        Log(FailureDetails);
      end;
    end;
  end;
  if AssociationFailures then
    MsgBox(CustomMessage('AssociationsFailed') + #13#10#13#10 + FailureDetails,
      mbInformation, MB_OK);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  // 失敗した場合だけ、設定画面を開く項目を選択状態にします。
  if (CurPageID = wpFinished) and AssociationFailures and
    (WizardForm.RunList.Items.Count > 1) then
    WizardForm.RunList.Checked[1] := True;
end;

procedure DeinitializeSetup();
begin
  if AssociationExtensions <> nil then AssociationExtensions.Free;
end;

function GetWindowThreadProcessId(Window: HWND; var ProcessId: DWORD): DWORD;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(DesiredAccess: DWORD; InheritHandle: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageName(Process: THandle; Flags: DWORD; ExeName: String; var Size: DWORD): BOOL;
  external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

// ウィンドウを作ったプロセスの実行ファイル。調べられないときは空文字列を返します。
function GetWindowExecutable(Window: HWND): String;
var
  ProcessId, Size: DWORD;
  Process: THandle;
begin
  Result := '';
  ProcessId := 0;
  GetWindowThreadProcessId(Window, ProcessId);
  if ProcessId = 0 then Exit;
  Process := OpenProcess($1000, False, ProcessId); // PROCESS_QUERY_LIMITED_INFORMATION
  if Process = 0 then Exit;
  Size := 32767;
  SetLength(Result, Size);
  if QueryFullProcessImageName(Process, 0, Result, Size) then
    SetLength(Result, Size)
  else
    Result := '';
  CloseHandle(Process);
end;

// 常駐しているアプリを終わらせてから、ファイルを削除します。終わらせないと、実行ファイルが残り、
// 通知領域のアイコンから古いアプリを使い続けられてしまいます。
// 常駐のウィンドウ（Helpers/Resident/TrayIcon.cs）は、WM_CLOSE を受け取るとアプリを終了します。
procedure CloseResidentApp();
var
  Window: HWND;
  Remaining: Integer;
begin
  Window := FindWindowByWindowName('ImageViewerTray');
  if Window = 0 then Exit;
  // 別のフォルダーで常駐しているポータブル版は終わらせません。
  if CompareText(GetWindowExecutable(Window), ExpandConstant('{app}\ImageViewer.exe')) <> 0 then Exit;
  PostMessage(Window, 16, 0, 0);
  // 回転の保存が終わるのを待つことがあります。ウィンドウが消えてからプロセスが終わるまでの時間も見込みます。
  Remaining := 100;
  while (Remaining > 0) and (FindWindowByWindowName('ImageViewerTray') <> 0) do
  begin
    Sleep(100);
    Remaining := Remaining - 1;
  end;
  Sleep(1500);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then CloseResidentApp();
end;

function GetDefaultAppsUri(Param: String): String;
var
  Version: TWindowsVersion;
begin
  GetWindowsVersionEx(Version);
  // アプリ専用 URI が標準で利用できる Windows 11 23H2 以降で使用します。
  // Windows 10 とそれ以前の Windows 11 は、共通の「既定のアプリ」を開きます。
  if (Version.Major >= 10) and (Version.Build >= 22631) then
    Result := 'ms-settings:defaultapps?registeredAppUser=Image%20Viewer'
  else
    Result := 'ms-settings:defaultapps';
end;
