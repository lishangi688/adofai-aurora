// 首页复用原生目录页。保留 /DIR、磁盘空间检查、路径校验和 Inno 的错误提示。
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34}_is1';
  WriteMarker = 'Local\Aurora.B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34.CriticalWork';

var
  PreviousVersion, InfFile: String;
  OptionsButton, ScopeButton: TNewButton;
  DesktopCheck, StartMenuCheck: TNewCheckBox;
  DesktopChanged, SwitchingScope: Boolean;

procedure ShowLicense(Sender: TObject);
begin
  MsgBox(WizardForm.LicenseMemo.Lines.Text, mbInformation, MB_OK);
end;

procedure ChangeDesktop(Sender: TObject);
begin
  DesktopChanged := True;
end;

// 只继承影响关闭和重启的开关。直接转发整个命令行会让旧的范围或 INF 再次覆盖首页选择。
function InheritedFlag(Name: String): String;
var
  I: Integer;
  Enabled: Boolean;
begin
  Enabled := False;
  for I := 1 to ParamCount do
    if SameText(ParamStr(I), '/' + Name) then
      Enabled := True;
  if InfFile <> '' then
    Enabled := GetIniBool('Setup', Name, Enabled, InfFile);
  Result := '';
  if Enabled then
    Result := ' /' + Name;
end;

// 安装范围在创建向导和 UAC 提权前就已确定。用户主动切换时以原用户身份重开同一个安装包，
// 让 Inno 重新选择注册表根、默认路径和提权方式，不在已提权的进程里模拟用户级安装。
procedure SwitchScope(Sender: TObject);
var
  Args, Path: String;
  Code: Integer;
begin
  if IsAdminInstallMode then
    Args := '/CURRENTUSER'
  else
    Args := '/ALLUSERS';
  Args := Args + ' /LANG=' + ActiveLanguage + InheritedFlag('NoRestart') +
    InheritedFlag('CloseApplications') + InheritedFlag('NoCloseApplications') +
    InheritedFlag('ForceCloseApplications') + InheritedFlag('NoForceCloseApplications') +
    InheritedFlag('RestartApplications') + InheritedFlag('NoRestartApplications');
  if DesktopCheck.Checked then
    Args := Args + ' /TASKS=desktopicon';
  if not StartMenuCheck.Checked then
    Args := Args + ' /NOICONS';

  Path := WizardForm.DirEdit.Text;
  if Pos('"', Path) > 0 then
  begin
    MsgBox(SetupMessage(msgInvalidDirName), mbError, MB_OK);
    Exit;
  end;
  if CompareText(Path, ExpandConstant('{autopf}\{#AppName}')) <> 0 then
    Args := Args + ' /DIR="' + Path + '"';

  SwitchingScope := ExecAsOriginalUser(ExpandConstant('{srcexe}'), Args, '',
    SW_SHOWNORMAL, ewNoWait, Code);
  if SwitchingScope then
    WizardForm.Close
  else
    MsgBox(FmtMessage(CustomMessage('SwitchError'), [SysErrorMessage(Code)]), mbError, MB_OK);
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if SwitchingScope then
    Confirm := False;
end;

procedure SetOptionsVisible(Expanded: Boolean);
begin
  WizardForm.DirEdit.ReadOnly := not Expanded;
  WizardForm.DirBrowseButton.Visible := Expanded;
  ScopeButton.Visible := Expanded;
  DesktopCheck.Visible := Expanded;
  StartMenuCheck.Visible := Expanded;
  if Expanded then
  begin
    OptionsButton.Caption := CustomMessage('Collapse');
    WizardForm.DirEdit.Width := WizardForm.DirBrowseButton.Left - ScaleX(10);
  end
  else
  begin
    OptionsButton.Caption := CustomMessage('Options');
    WizardForm.DirEdit.Width := WizardForm.SelectDirPage.ClientWidth;
  end;
end;

procedure ToggleOptions(Sender: TObject);
begin
  SetOptionsVisible(WizardForm.DirEdit.ReadOnly);
end;

procedure InitializeWizard;
var
  Banner: TBitmapImage;
  LicenseButton: TNewButton;
  Scope, Tasks: String;
  W, H, Y, Gap, BannerHeight: Integer;
begin
  // HKA 跟随本次安装范围。/DIR 和 /LOADINF 可覆盖原路径；这种情况及旧目录已丢失时允许改目录。
  if (WizardForm.PrevAppDir <> '') and DirExists(WizardForm.PrevAppDir) and
     SameText(WizardForm.DirEdit.Text, RemoveBackslashUnlessRoot(WizardForm.PrevAppDir)) then
    if not RegQueryStringValue(HKA, UninstallKey, 'DisplayVersion', PreviousVersion) then
      GetVersionNumbersString(AddBackslash(WizardForm.PrevAppDir) + '{#AppExeName}', PreviousVersion);

  if IsAdminInstallMode then
    Scope := CustomMessage('ScopeAll')
  else
    Scope := CustomMessage('ScopeUser');

  // 以原生按钮高度和磁盘提示的位置为基准，由下往上排版，留给插画的空间随 DPI 和字体变化。
  W := WizardForm.SelectDirPage.ClientWidth;
  H := WizardForm.DirBrowseButton.Height;
  Gap := ScaleY(8);
  Y := WizardForm.DiskSpaceLabel.Top - Gap - H;

  OptionsButton := TNewButton.Create(WizardForm);
  OptionsButton.Parent := WizardForm.SelectDirPage;
  OptionsButton.SetBounds(0, Y, ScaleX(112), H);
  OptionsButton.OnClick := @ToggleOptions;
  OptionsButton.Visible := PreviousVersion = '';

  ScopeButton := TNewButton.Create(WizardForm);
  ScopeButton.Parent := WizardForm.SelectDirPage;
  ScopeButton.SetBounds(ScaleX(122), Y, ScaleX(154), H);
  if IsAdminInstallMode then
    ScopeButton.Caption := CustomMessage('ToUser')
  else
    ScopeButton.Caption := CustomMessage('ToAll');
  ScopeButton.OnClick := @SwitchScope;

  LicenseButton := TNewButton.Create(WizardForm);
  LicenseButton.Parent := WizardForm.SelectDirPage;
  LicenseButton.SetBounds(W - ScaleX(112), Y, ScaleX(112), H);
  LicenseButton.Caption := CustomMessage('License');
  LicenseButton.OnClick := @ShowLicense;

  Y := Y - Gap - H;
  DesktopCheck := TNewCheckBox.Create(WizardForm);
  DesktopCheck.Parent := WizardForm.SelectDirPage;
  DesktopCheck.SetBounds(0, Y, W div 2, H);
  DesktopCheck.Caption := CustomMessage('CreateDesktopIcon');
  InfFile := ExpandConstant('{param:LOADINF|}');
  Tasks := ExpandConstant('{param:TASKS|}');
  if Tasks = '' then
    Tasks := ExpandConstant('{param:MERGETASKS|}');
  if InfFile <> '' then
    Tasks := GetIniString('Setup', 'Tasks', Tasks, InfFile);
  Tasks := Lowercase(Tasks);
  DesktopCheck.Checked := (Pos(',desktopicon,', ',' + Tasks + ',') > 0) or
                          (Pos(',*desktopicon,', ',' + Tasks + ',') > 0);
  DesktopCheck.OnClick := @ChangeDesktop;

  StartMenuCheck := TNewCheckBox.Create(WizardForm);
  StartMenuCheck.Parent := WizardForm.SelectDirPage;
  StartMenuCheck.SetBounds(W div 2, Y, W div 2, H);
  StartMenuCheck.Caption := CustomMessage('StartMenu');
  StartMenuCheck.Checked := not WizardForm.NoIconsCheck.Checked;

  Y := Y - Gap - H;
  WizardForm.DirEdit.Top := Y + (H - WizardForm.DirEdit.Height) div 2;
  WizardForm.DirBrowseButton.Top := Y;
  WizardForm.DirEdit.AutoSelect := False;
  SetOptionsVisible(False);

  Y := Y - H;
  WizardForm.SelectDirBitmapImage.Visible := False;
  WizardForm.SelectDirBrowseLabel.Visible := False;
  WizardForm.SelectDirLabel.SetBounds(0, Y, W, H);
  WizardForm.SelectDirLabel.ShowAccelChar := True;
  WizardForm.SelectDirLabel.FocusControl := WizardForm.DirEdit;
  WizardForm.SelectDirLabel.Caption := FmtMessage(CustomMessage('Location'), [Scope]);

  ExtractTemporaryFile('aurora-banner.bmp');
  Banner := TBitmapImage.Create(WizardForm);
  Banner.Parent := WizardForm.SelectDirPage;
  Banner.AutoSize := False;
  Banner.Stretch := True;
  BannerHeight := W * 470 div 1774;
  if BannerHeight > Y - Gap then
    BannerHeight := Y - Gap;
  Banner.SetBounds(0, 0, W, BannerHeight);
  Banner.Bitmap.LoadFromFile(ExpandConstant('{tmp}\aurora-banner.bmp'));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID <> wpSelectDir then
    Exit;

  if PreviousVersion <> '' then
  begin
    WizardForm.PageNameLabel.Caption := FmtMessage(CustomMessage('UpgradeTitle'), [PreviousVersion]);
    WizardForm.PageDescriptionLabel.Caption := CustomMessage('UpgradeHint');
    WizardForm.NextButton.Caption := CustomMessage('Upgrade');
  end
  else
  begin
    WizardForm.PageNameLabel.Caption := CustomMessage('InstallTitle');
    WizardForm.PageDescriptionLabel.Caption := CustomMessage('InstallHint');
    WizardForm.NextButton.Caption := CustomMessage('QuickInstall');
  end;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // 首页可查看完整许可证。Inno 直到任务页才合并上次选择和命令行参数，
  // 因此只在这里覆盖用户确实改过的选项，静默安装继续遵循 /TASKS、/MERGETASKS。
  if (PageID = wpSelectTasks) and DesktopChanged then
  begin
    if DesktopCheck.Checked then
      WizardSelectTasks('desktopicon')
    else
      WizardSelectTasks('!desktopicon');
  end;
  Result := (PageID = wpLicense) or (PageID = wpSelectTasks);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpSelectDir then
    WizardForm.NoIconsCheck.Checked := not StartMenuCheck.Checked;

  if not WizardSilent and ((CurPageID = wpSelectDir) or (CurPageID = wpPreparing)) then
    if CheckForMutexes(WriteMarker) then
    begin
      MsgBox(CustomMessage('Writing'), mbInformation, MB_OK);
      Result := False;
    end;
end;

// 静默安装也必须检查。返回错误让 Inno 停在准备页，在关闭程序或复制文件之前中止。
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if CheckForMutexes(WriteMarker) then
    Result := CustomMessage('Writing');
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  if MaxProgress > 0 then
    WizardForm.PageNameLabel.Caption := CustomMessage('Progress') + '    ' +
      IntToStr(Trunc(100.0 * CurProgress / MaxProgress)) + '%';
end;
