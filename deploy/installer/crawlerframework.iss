; CrawlerFramework 的 Windows 安装包定义（Inno Setup 6）
;
; 为什么是用户级安装（PrivilegesRequired=lowest + {localappdata}\Programs）：
;   程序默认把数据写在程序目录下的 crawler_data（appsettings.json 里 fileSystemPath 的相对路径），
;   装进 Program Files 后普通用户对这个目录没有写权限，第一次抓取就会失败。
;   装到用户目录既不需要管理员，数据目录也天然可写。
;
; 数据目录与程序目录同处一地带来的取舍：升级覆盖安装不会动 crawler_data（[Files] 里明确排除），
; 卸载时默认也不删，只在卸载流程里问一次。

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0-dev"
#endif

#ifndef PublishDir
  #define PublishDir "publish"
#endif

#define MyAppName "CrawlerFramework"
#define MyAppVersionShort MyAppVersion
#define MyAppPublisher "myh0420"
#define MyAppUrl "https://github.com/myh0420/CrawlerFramework"
#define MyAppExeName "CrawlerMonitor.exe"

[Setup]
; AppId 固定不变：改了等于变成一个全新产品，旧版本的卸载项会留在系统里
AppId={{9F3A6C1E-7B24-4D8A-8E51-2C6D4B9F0A17}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersionShort}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppUrl}
AppSupportURL={#MyAppUrl}/issues
AppUpdatesURL={#MyAppUrl}/releases
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=output
OutputBaseFilename=CrawlerFramework-{#MyAppVersionShort}-win-x64
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64
MinVersion=10.0
UninstallDisplayName={#MyAppName} {#MyAppVersionShort}
UninstallDisplayIcon={app}\{#MyAppExeName}
; 未签名安装包：SmartScreen 会提示"未知发布者"，这一点在安装前的说明里写清，不让它变成惊吓
InfoBeforeFile=安装前必读.txt

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: checkedonce

[Files]
; 程序本体：publish 出来的全部文件。
; 排除两项：crawler_data（构建机上残留的抓取数据，绝不能装进用户机器）、*.pdb（调试符号，几十 MB）
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "crawler_data\*,*.pdb"
; 安装版专用配置：固定监听 127.0.0.1:5180（只本机可访问），并打开滚动日志
Source: "appsettings.Production.json"; DestDir: "{app}"; Flags: ignoreversion
Source: "使用说明.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "启动后访问 http://127.0.0.1:5180"
Name: "{group}\使用说明"; Filename: "{app}\使用说明.txt"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Description: "启动 {#MyAppName}（会打开一个控制台窗口，关闭它即停止服务）"; Flags: nowait postinstall skipifsilent
Filename: "{app}\使用说明.txt"; Description: "查看使用说明"; Flags: shellexec postinstall skipifsilent unchecked

[UninstallDelete]
; 只删日志：抓取数据在卸载时单独询问，误删一次等于把用户的抓取结果清零
Type: filesandordirs; Name: "{app}\logs"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usUninstall then
  begin
    DataDir := ExpandConstant('{app}\crawler_data');
    if DirExists(DataDir) then
    begin
      if MsgBox('是否同时删除抓取数据？' + #13#10 + #13#10 +
                '目录：' + DataDir + #13#10 + #13#10 +
                '选「是」：连同已抓取的页面、内容块一起删除，不可恢复。' + #13#10 +
                '选「否」：保留数据，之后重装同一版本可以继续用。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
