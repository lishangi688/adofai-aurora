// 首页复用原生目录页。保留 /DIR、磁盘空间检查、路径校验和 Inno 的错误提示。
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34}_is1';
  WriteMarker = 'Local\Aurora.B7E4C1D2-9A3F-4E58-8C11-2F6D7A9B0C34.CriticalWork';
  GWL_STYLE = -16;
  BS_BITMAP = $80;
  BM_SETIMAGE = $F7;

var
  PreviousVersion: String;
  OptionsButton: TNewButton;
  DesktopCheck, StartMenuCheck: TNewCheckBox;
  DesktopChanged: Boolean;
  HeroVersion, HeroTitle, HeroHint, PercentLabel, TipLabel, RetryLabel: TNewStaticText;
  LicenseButton: TNewButton;
  LicenseNotice: TNewStaticText;
  CloseButton: TNewButton;
  Artwork: TArrayOfGraphic;
  ActionImage: TBitmap;
  ArtworkVisible: Boolean;
  Margin, BodyTop: Integer;
  Muted, Accent: TColor;
  LastPercent: Integer;
  Reinstall, OlderVersion, WriteBlocked: Boolean;

function GetWindowLong(Wnd: HWND; Index: Integer): Integer;
  external 'GetWindowLongW@user32.dll stdcall';
function SetWindowLong(Wnd: HWND; Index, Value: Integer): Integer;
  external 'SetWindowLongW@user32.dll stdcall';

procedure ChangeDesktop(Sender: TObject);
begin
  DesktopChanged := True;
end;

procedure SetOptionsVisible(Expanded: Boolean);
begin
  WizardForm.DirEdit.ReadOnly := not Expanded;
  WizardForm.DirBrowseButton.Visible := Expanded;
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

// 字体、间距和插画统一以 Inno 最终缩放后的客户区为准。
function UnitY(Value: Integer): Integer;
begin
  Result := (WizardForm.ClientHeight * Value + 227) div 454;
end;

// 许可全文较长，用可滚动的只读文本框，避免大字体下按钮超出屏幕。
procedure ShowLicense(Sender: TObject);
var
  Dialog: TSetupForm;
  LicenseText: TNewMemo;
  Done: TNewButton;
  Pad: Integer;
begin
  // CreateCustomForm 会按对话框字体缩放初始尺寸，避免重复应用 UnitY。
  Dialog := CreateCustomForm(626, 416, True, True);
  try
    Dialog.Caption := 'Aurora · MIT 许可证';
    Pad := UnitY(18);
    LicenseText := TNewMemo.Create(Dialog);
    LicenseText.Parent := Dialog;
    LicenseText.SetBounds(Pad, Pad, Dialog.ClientWidth - 2 * Pad, Dialog.ClientHeight - UnitY(86));
    LicenseText.ReadOnly := True;
    LicenseText.ScrollBars := ssVertical;
    LicenseText.Lines.Assign(WizardForm.LicenseMemo.Lines);
    Done := TNewButton.Create(Dialog);
    Done.Parent := Dialog;
    Done.Caption := '关闭';
    Done.SetBounds(Dialog.ClientWidth - Pad - UnitY(92), Dialog.ClientHeight - UnitY(52), UnitY(92), UnitY(34));
    Done.Default := True;
    Done.Cancel := True;
    Done.ModalResult := mrCancel;
    Dialog.ActiveControl := Done;
    Dialog.FlipAndCenterIfNeeded(True, WizardForm, False);
    Dialog.ShowModal;
  finally
    Dialog.Free;
  end;
end;

procedure TextStyle(LabelCtrl: TNewStaticText; Size: Integer; Color: TColor);
begin
  LabelCtrl.Font.Name := 'Microsoft YaHei UI';
  LabelCtrl.Font.Height := -UnitY(Size);
  if not HighContrastActive then
  begin
    LabelCtrl.StyleElements := LabelCtrl.StyleElements - [seFont];
    LabelCtrl.Font.Color := Color;
  end;
end;

function NewLabel(Owner: TWinControl; X, Y, W, H, Size: Integer; Color: TColor): TNewStaticText;
begin
  Result := TNewStaticText.Create(WizardForm);
  Result.Parent := Owner;
  Result.AutoSize := False;
  Result.ShowAccelChar := False;
  Result.SetBounds(X, Y, W, H);
  TextStyle(Result, Size, Color);
end;

procedure InitializeArtwork;
var
  X, W: Integer;
  TitleColor, DetailColor: TColor;
begin
  Muted := StrToColor('#55637D');
  Accent := StrToColor('#3456CA');
  if IsDarkInstallMode then
  begin
    Muted := StrToColor('#ADB8CF');
    Accent := StrToColor('#AFF1DD');
  end;
  // /NOSTYLE 及系统高对比度下，Inno 不支持自定义背景。
  if WizardForm.OuterNotebook.ParentBackground and not HighContrastActive and not WizardSilent then
  begin
    SetLength(Artwork, 1);
    Artwork[0] := TPngImage.Create;
    ExtractTemporaryFile('aurora-wizard.png');
    Artwork[0].LoadFromFile(ExpandConstant('{tmp}\aurora-wizard.png'));
  end;
  TitleColor := clWhite;
  DetailColor := StrToColor('#B6CEF9');
  if GetArrayLength(Artwork) = 0 then
  begin
    TitleColor := clWindowText;
    DetailColor := clWindowText;
  end;
  // 页标题放在窗体上，以便目录页、进度页和完成页共用。
  X := UnitY(52);
  W := WizardForm.ClientWidth - 2 * X;
  HeroVersion := NewLabel(WizardForm, X, UnitY(72), W, UnitY(24), 15, DetailColor);
  HeroTitle := NewLabel(WizardForm, X, UnitY(96), W, UnitY(62), 38, TitleColor);
  HeroTitle.Font.Style := [fsBold];
  HeroHint := NewLabel(WizardForm, X, UnitY(158), W, UnitY(36), 15, TitleColor);
  if GetArrayLength(Artwork) = 0 then
  begin
    HeroVersion.Color := clWindow;
    HeroTitle.Color := clWindow;
    HeroHint.Color := clWindow;
  end;
end;

// 只换原生按钮的内容，保留其可访问名称、焦点、快捷键、校验和下一步事件。
// 准备页可能有重试或重启操作，离开品牌页时先还原按钮的文本模式。
procedure SetActionImage(ShowImage: Boolean);
var
  B: TNewButton;
  C: TCanvas;
  W, H: Integer;
  Text: String;
begin
  B := WizardForm.NextButton;
  if ActionImage <> nil then
  begin
    SendMessage(B.Handle, BM_SETIMAGE, 0, 0);
    SetWindowLong(B.Handle, GWL_STYLE, GetWindowLong(B.Handle, GWL_STYLE) and not BS_BITMAP);
    ActionImage.Free;
    ActionImage := nil;
  end;
  if not ShowImage or not ArtworkVisible then Exit;

  W := B.Width - UnitY(4);
  H := B.Height - UnitY(4);
  ActionImage := TBitmap.Create;
  ActionImage.Width := W;
  ActionImage.Height := H;
  C := ActionImage.Canvas;
  C.Brush.Color := StrToColor('#AFF1DD');
  C.Pen.Color := C.Brush.Color;
  C.Rectangle(0, 0, W, H);
  C.Font.Assign(B.Font);
  C.Font.Color := StrToColor('#0C2B30');
  Text := B.Caption;
  StringChangeEx(Text, '&', '', True);
  C.TextOut((W - C.TextWidth(Text)) div 2, (H - C.TextHeight(Text)) div 2, Text);
  SetWindowLong(B.Handle, GWL_STYLE, GetWindowLong(B.Handle, GWL_STYLE) or BS_BITMAP);
  SendMessage(B.Handle, BM_SETIMAGE, 0, ActionImage.Handle);
end;

procedure DeinitializeSetup;
begin
  if ActionImage <> nil then ActionImage.Free;
  if GetArrayLength(Artwork) > 0 then Artwork[0].Free;
end;

procedure FinishWithoutLaunch(Sender: TObject);
begin
  if (WizardForm.CurPageID = wpFinished) and WizardForm.NextButton.Enabled and
     (WizardForm.RunList.Items.Count = 1) then
  begin
    WizardForm.RunList.Checked[0] := False;
    WizardForm.NextButton.OnClick(WizardForm.NextButton);
  end;
end;

procedure InitializeOptions(Scope: String);
var
  Tasks, InfFile: String;
  W, H, Y: Integer;
begin
  W := WizardForm.SelectDirPage.ClientWidth;
  H := UnitY(30);
  Y := BodyTop - WizardForm.InnerNotebook.Top;

  OptionsButton := TNewButton.Create(WizardForm);
  OptionsButton.Parent := WizardForm.SelectDirPage;
  OptionsButton.SetBounds(W - UnitY(106), Y, UnitY(106), H);
  OptionsButton.OnClick := @ToggleOptions;
  OptionsButton.Visible := PreviousVersion = '';

  WizardForm.SelectDirBitmapImage.Visible := False;
  WizardForm.SelectDirBrowseLabel.Visible := False;
  WizardForm.SelectDirLabel.SetBounds(0, Y + UnitY(4), W div 2, H);
  WizardForm.SelectDirLabel.Font.Height := -UnitY(15);
  WizardForm.SelectDirLabel.Font.Style := [fsBold];
  WizardForm.SelectDirLabel.ShowAccelChar := True;
  WizardForm.SelectDirLabel.FocusControl := WizardForm.DirEdit;
  WizardForm.SelectDirLabel.Caption := FmtMessage(CustomMessage('Location'), [Scope]);
  WizardForm.DiskSpaceLabel.SetBounds(W div 2, Y + UnitY(6), W div 2 - UnitY(122), H);
  WizardForm.DiskSpaceLabel.Alignment := taRightJustify;
  TextStyle(WizardForm.DiskSpaceLabel, 13, Muted);

  Y := Y + UnitY(39);
  WizardForm.DirBrowseButton.SetBounds(W - UnitY(86), Y, UnitY(86), H);
  WizardForm.DirEdit.Font.Height := -UnitY(14);
  WizardForm.DirEdit.Top := Y + (H - WizardForm.DirEdit.Height) div 2;
  WizardForm.DirEdit.AutoSelect := False;
  Y := Y + UnitY(38);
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

  if PreviousVersion <> '' then
  begin
    WizardForm.DiskSpaceLabel.Width := W div 2;
    NewLabel(WizardForm.SelectDirPage, 0, Y, W, H, 13, Muted).Caption :=
      '如果正在安装 Mod 或更改加载器，请等操作完成后再继续。';
  end;
  SetOptionsVisible(False);
  WizardForm.DirEdit.TabOrder := 0;
  OptionsButton.TabOrder := 1;
  WizardForm.DirBrowseButton.TabOrder := 2;
end;

procedure InitializeWizard;
var
  Scope: String;
  W, H, Y, FooterY: Integer;
  Current, Target: Int64;
begin
  // HKA 跟随本次安装范围。/DIR 或 /LOADINF 指向其他目录时，允许正常选择路径。
  if (WizardForm.PrevAppDir <> '') and DirExists(WizardForm.PrevAppDir) and
     SameText(WizardForm.DirEdit.Text, RemoveBackslashUnlessRoot(WizardForm.PrevAppDir)) then
    if not RegQueryStringValue(HKA, UninstallKey, 'DisplayVersion', PreviousVersion) then
      GetVersionNumbersString(AddBackslash(WizardForm.PrevAppDir) + '{#AppExeName}', PreviousVersion);
  if IsAdminInstallMode then
    Scope := CustomMessage('ScopeAll')
  else
    Scope := CustomMessage('ScopeUser');
  if StrToVersion(PreviousVersion, Current) and StrToVersion('{#AppVersion}', Target) then
  begin
    Reinstall := ComparePackedVersion(Current, Target) = 0;
    OlderVersion := ComparePackedVersion(Current, Target) > 0;
  end;

  InitializeArtwork;
  Margin := WizardForm.InnerNotebook.Left;
  BodyTop := UnitY(265);
  FooterY := WizardForm.ClientHeight - UnitY(60);
  // 先为底栏留出空间，再布局 Notebook 子控件，避免 Inno 自动锚定遮住按钮。
  WizardForm.OuterNotebook.Height := FooterY - UnitY(5);
  WizardForm.Bevel.Visible := False;
  WizardForm.NextButton.Font.Name := 'Microsoft YaHei UI';
  WizardForm.NextButton.Font.Height := -UnitY(15);
  WizardForm.NextButton.Font.Style := [fsBold];
  // 初始化后避免切换样式重建按钮句柄。VCL 样式会在位图上重复绘制标题。
  if GetArrayLength(Artwork) > 0 then WizardForm.NextButton.StyleElements := [];
  WizardForm.NextButton.SetBounds(WizardForm.ClientWidth - Margin - UnitY(142), FooterY, UnitY(142), UnitY(40));
  WizardForm.CancelButton.SetBounds(WizardForm.NextButton.Left - UnitY(104), FooterY, UnitY(92), UnitY(40));
  WizardForm.BackButton.SetBounds(WizardForm.CancelButton.Left - UnitY(104), FooterY, UnitY(92), UnitY(40));
  WizardForm.NextButton.BringToFront;
  WizardForm.CancelButton.BringToFront;
  WizardForm.BackButton.BringToFront;

  LicenseNotice := NewLabel(WizardForm, Margin, FooterY + UnitY(11), UnitY(105), UnitY(26), 13, Muted);
  LicenseNotice.Caption := '继续即表示接受';
  LicenseNotice.Visible := False;
  LicenseButton := TNewButton.Create(WizardForm);
  LicenseButton.Parent := WizardForm;
  LicenseButton.SetBounds(Margin + UnitY(104), FooterY + UnitY(5), UnitY(112), UnitY(30));
  LicenseButton.Caption := 'MIT 许可证(&L)';
  LicenseButton.OnClick := @ShowLicense;
  LicenseButton.Visible := False;
  InitializeOptions(Scope);

  W := WizardForm.InstallingPage.ClientWidth;
  H := UnitY(30);
  Y := BodyTop - WizardForm.InnerNotebook.Top + UnitY(4);
  WizardForm.StatusLabel.SetBounds(0, Y, W - UnitY(96), H);
  WizardForm.StatusLabel.Font.Height := -UnitY(16);
  WizardForm.StatusLabel.Font.Style := [fsBold];
  PercentLabel := NewLabel(WizardForm.InstallingPage, W - UnitY(95), Y, UnitY(95), H, 17, Accent);
  PercentLabel.Alignment := taRightJustify;
  PercentLabel.Font.Style := [fsBold];
  PercentLabel.Caption := '0%';
  WizardForm.ProgressGauge.SetBounds(0, Y + UnitY(39), W, UnitY(9));
  WizardForm.FilenameLabel.Visible := False;
  TipLabel := NewLabel(WizardForm.InstallingPage, 0, Y + UnitY(68), W, H, 14, Muted);
  RetryLabel := NewLabel(WizardForm.PreparingPage, 0, Y + UnitY(20), W, UnitY(68), 15, Muted);
  RetryLabel.Caption := '请等 Mod 或加载器操作完成，返回上一步后重试。';
  RetryLabel.Visible := False;
  CloseButton := TNewButton.Create(WizardForm);
  CloseButton.Parent := WizardForm;
  CloseButton.SetBounds(WizardForm.CancelButton.Left, FooterY, UnitY(92), UnitY(40));
  CloseButton.Caption := '稍后启动';
  CloseButton.Cancel := True;
  CloseButton.OnClick := @FinishWithoutLaunch;
  CloseButton.Visible := False;
  LastPercent := -1;
end;

<event('CurPageChanged')>
procedure UpdateWizardPage(CurPageID: Integer);
var
  ShowHero, Finished, Preparing, ShowRetry: Boolean;
begin
  // 需要重启、没有可启动程序或增加了其他完成任务时，保留原生完成页。
  Finished := (CurPageID = wpFinished) and WizardForm.RunList.Visible and
    (WizardForm.RunList.Items.Count = 1) and not WizardForm.YesRadio.Visible and not WizardSilent;
  if Finished then Finished := WizardForm.RunList.ItemEnabled[0] and WizardForm.RunList.Checked[0] and
    (WizardForm.RunList.ItemCaption[0] = CustomMessage('Launch'));
  // Restart Manager 检查文件占用时也会多次进入准备页；有提示时让出完整页面。
  Preparing := (CurPageID = wpPreparing) and not WizardForm.PreparingLabel.Visible;
  ShowRetry := WriteBlocked and (CurPageID = wpPreparing) and WizardForm.PreparingLabel.Visible and
    not WizardForm.PreparingYesRadio.Visible and not WizardForm.PreparingMemo.Visible and not WizardSilent;
  ShowHero := (CurPageID = wpSelectDir) or Preparing or ShowRetry or (CurPageID = wpInstalling) or Finished;
  RetryLabel.Visible := ShowRetry;
  WizardForm.CancelButton.Left := CloseButton.Left;
  WizardForm.BackButton.Left := CloseButton.Left - UnitY(104);
  LicenseNotice.Visible := CurPageID = wpSelectDir;
  LicenseButton.Visible := LicenseNotice.Visible;
  CloseButton.Visible := Finished;
  WizardForm.MainPanel.Visible := not ShowHero;
  HeroTitle.Visible := ShowHero;
  HeroVersion.Visible := ShowHero;
  HeroHint.Visible := ShowHero;
  if (GetArrayLength(Artwork) > 0) and (ShowHero <> ArtworkVisible) then
  begin
    try
      if ShowHero then WizardSetBackImage(Artwork, True, True, 255)
      else WizardSetBackImage([], True, True, 255);
      ArtworkVisible := ShowHero;
    except
      Log('无法显示安装插画：' + GetExceptionMessage);
      HeroVersion.Font.Color := clWindowText;
      HeroTitle.Font.Color := clWindowText;
      HeroHint.Font.Color := clWindowText;
    end;
  end;
  SetActionImage(False);
  if not ShowHero then Exit;

  HeroTitle.BringToFront;
  HeroVersion.BringToFront;
  HeroHint.BringToFront;
  HeroVersion.Caption := '版本   {#AppVersion}';
  HeroHint.Caption := CustomMessage('InstallHint');
  if CurPageID = wpSelectDir then
  begin
    HeroTitle.Caption := 'Aurora';
    WizardForm.NextButton.Caption := CustomMessage('QuickInstall');
    if PreviousVersion <> '' then
    begin
      HeroVersion.Caption := '已安装   ' + PreviousVersion + '    →    {#AppVersion}';
      HeroTitle.Caption := '升级 Aurora';
      HeroHint.Caption := CustomMessage('UpgradeHint');
      WizardForm.NextButton.Caption := CustomMessage('Upgrade');
      if Reinstall then
      begin
        HeroTitle.Caption := '重新安装 Aurora';
        WizardForm.NextButton.Caption := '重新安装(&I)';
        HeroVersion.Caption := '已安装   {#AppVersion}';
      end
      else if OlderVersion then
      begin
        HeroTitle.Caption := '安装旧版 Aurora';
        HeroHint.Caption := '即将用较早版本覆盖当前版本，请先备份设置。';
        WizardForm.NextButton.Caption := '安装旧版(&I)';
      end;
    end;
    if not WizardSilent and WizardForm.DirEdit.ReadOnly then WizardForm.ActiveControl := WizardForm.NextButton;
    SetActionImage(True);
  end
  else if ShowRetry then
  begin
    // 目录页确认后才开始写入的竞态：只接管这一条错误，其他提示保留原生布局。
    HeroTitle.Caption := '暂时无法安装';
    HeroHint.Caption := 'Aurora 正在写入游戏目录。';
    WizardForm.PreparingErrorBitmapImage.Visible := False;
    WizardForm.PreparingLabel.Visible := False;
    WizardForm.NextButton.Visible := False;
    WizardForm.CancelButton.Left := WizardForm.NextButton.Left + WizardForm.NextButton.Width - WizardForm.CancelButton.Width;
    WizardForm.BackButton.Left := WizardForm.CancelButton.Left - UnitY(104);
    WizardForm.ActiveControl := WizardForm.BackButton;
    WriteBlocked := False;
  end
  else if Preparing then
  begin
    HeroTitle.Caption := '正在准备安装';
    HeroHint.Caption := '正在检查文件是否被其他程序占用。';
  end
  else if CurPageID = wpInstalling then
  begin
    if (PreviousVersion <> '') and not Reinstall and not OlderVersion then HeroTitle.Caption := '正在升级 Aurora'
    else HeroTitle.Caption := CustomMessage('Progress');
    TipLabel.Caption := '在「版本管理」中添加本地游戏目录，就能在启动页切换。';
    WizardForm.CancelButton.Left := WizardForm.NextButton.Left + WizardForm.NextButton.Width - WizardForm.CancelButton.Width;
  end
  else if Finished then
  begin
    // 小安装包的最后一次进度回调可能未到 100%，此时 Inno 已确认安装成功。
    PercentLabel.Caption := '100%';
    if (PreviousVersion <> '') and not Reinstall and not OlderVersion then HeroTitle.Caption := '升级完成'
    else HeroTitle.Caption := '安装完成';
    HeroVersion.Caption := 'Aurora   {#AppVersion}';
    WizardForm.WizardBitmapImage2.Visible := False;
    WizardForm.FinishedHeadingLabel.Visible := False;
    WizardForm.FinishedLabel.SetBounds(Margin, BodyTop + UnitY(26), WizardForm.ClientWidth - 2 * Margin, UnitY(66));
    TextStyle(WizardForm.FinishedLabel, 15, Muted);
    if PreviousVersion <> '' then WizardForm.FinishedLabel.Caption := '已保留原有的游戏实例、收藏和设置。'
    else WizardForm.FinishedLabel.Caption := '首次打开时，向导会帮你选择游戏目录、配置 UMM 加载器和 Mod 来源。';
    WizardForm.RunList.Visible := False;
    WizardForm.NextButton.Caption := CustomMessage('Launch');
    WizardForm.ActiveControl := WizardForm.NextButton;
    SetActionImage(True);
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
      TaskDialogMsgBox('请稍后再安装', CustomMessage('Writing'), mbInformation, MB_OK, ['返回安装程序'], 0);
      Result := False;
    end;
end;

// 静默安装也必须检查。返回错误让 Inno 停在准备页，在关闭程序或复制文件之前中止。
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  WriteBlocked := CheckForMutexes(WriteMarker);
  if WriteBlocked then
    Result := CustomMessage('Writing');
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  Percent: Integer;
begin
  if MaxProgress > 0 then
  begin
    Percent := Trunc(100.0 * CurProgress / MaxProgress);
    if Percent = LastPercent then Exit;
    if (LastPercent < 70) and (Percent >= 70) then
      TipLabel.Caption := '在「设置 → 外观与游戏」中，可以更换启动页背景。';
    LastPercent := Percent;
    PercentLabel.Caption := IntToStr(Percent) + '%';
  end;
end;
