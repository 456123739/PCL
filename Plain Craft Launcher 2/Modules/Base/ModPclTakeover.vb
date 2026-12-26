Imports System.Diagnostics
Imports System.IO
Imports System.Runtime.InteropServices
Imports Microsoft.Win32

''' <summary>
''' 首次运行 NSCL 时自动寻找本机的原版 PCL，并接手它的本地设置、个性化资源与游戏目录。
''' 账号与大部分 Registry 设置仍由 HKCU\Software\PCL 共用（RegFolder 仍为 PCL），
''' 因此不会复制或改写原 PCL 的登录缓存，也不会改变原 PCL 的快捷方式。
''' 游戏文件夹只记录路径，不复制 .minecraft 数据。
''' </summary>
Public Module ModPclTakeover

    Public TakeoverNotice As String = ""

    Private Const MarkerName As String = "PCL-Takeover.ini"
    Private Const ImportFolderName As String = "原 PCL 游戏目录"
    Private _ScanVisitedCount As Integer

    Public Class TakeoverResult
        Public Success As Boolean
        Public SourceBase As String
        Public SetupImported As Boolean
        Public GameFolders As New List(Of String)
        Public CopiedFiles As Integer
        Public Notice As String
    End Class

    Private Class PclCandidate
        Public Base As String
        Public Priority As Integer
        Public Source As String
    End Class

    Private Function MarkerPath() As String
        Return Paths.BaseThenName & MarkerName
    End Function

    ''' <summary>
    ''' 启动阶段调用：若尚未接手且本机存在 PCL，则自动导入一次。
    ''' </summary>
    Public Sub AutoTakeover()
        Try
            If FileUtils.Exists(MarkerPath()) Then Return
            Dim OldBase As String = FindInstalledPclBase()
            If String.IsNullOrEmpty(OldBase) Then
                Logger.Info("未找到可接手的原版 PCL")
                '避免之后每次启动都做一遍有界扫描；仍可随时拖入原 PCL 快捷方式手动接手。
                WriteTakeoverMarker("", New TakeoverResult With {.Notice = "未找到可接手的原版 PCL"}, "NotFound")
                Return
            End If
            Logger.Info("发现原版 PCL，准备接手：" & OldBase)
            Dim Result As TakeoverResult = ExecuteTakeover(OldBase, False)
            If Result.Success Then
                Logger.Info("已接手原版 PCL：" & OldBase)
                TakeoverNotice = Result.Notice
            Else
                Logger.Warn("接手原版 PCL 未完成：" & Result.Notice)
            End If
        Catch ex As Exception
            Logger.Error(ex, "自动接手原版 PCL 失败")
        End Try
    End Sub

    ''' <summary>
    ''' 处理手动拖入的 PCL 快捷方式、程序或数据文件夹。
    ''' 返回 True 表示拖入对象被识别为 PCL（包括用户取消确认）；False 表示不是可识别的 PCL。
    ''' </summary>
    Public Function TryImportFromPath(InputPath As String) As Boolean
        Try
            'COM 的 WScript.Shell 在 UI 线程（STA）上解析 .lnk 最可靠；文件拖放回调位于后台线程。
            Dim OldBase As String = RunInUiWait(Function() ResolveDroppedPclBase(InputPath))
            If String.IsNullOrEmpty(OldBase) Then Return False
            Dim OldData As String = OldBase & "PCL\"
            If Not Directory.Exists(OldData) Then Return False
            Dim Message As String =
                "已识别到原版 PCL：" & vbCrLf & CleanPath(OldBase) & vbCrLf & vbCrLf &
                "将接手它的本地设置、个性化资源与游戏目录。账号和正版登录缓存与旧 PCL 共用，不会复制。"
            If FileUtils.Exists(MarkerPath()) Then
                Message &= vbCrLf & vbCrLf & "此前已接手过一次；本次会以当前选择的 PCL 为准重新接手。"
            End If
            If MyMsgBox(Message & vbCrLf & vbCrLf & "继续吗？", "接手原 PCL 数据", "接手", "取消", IsWarn:=True) <> 1 Then Return True

            Dim Result As TakeoverResult = ExecuteTakeover(OldBase, True)
            If Result.Success Then
                ' 正在运行中的设置页可能仍持有旧值；已接手的设置需重启后完全生效。
                Try
                    McFolderRefreshAfterTakeover()
                Catch ex As Exception
                    Logger.Warn(ex, "接手后刷新 Minecraft 文件夹失败")
                End Try
                If Not String.IsNullOrEmpty(Result.Notice) Then
                    Result.Notice &= "部分设置重启 NSCL 后生效。"
                    TakeoverNotice = ""
                    RunInUi(Sub() Hint(Result.Notice, HintType.Green))
                End If
            Else
                RunInUi(Sub() Hint(If(Result.Notice = "", "接手失败，请查看日志。", Result.Notice), HintType.Red))
            End If
            Return True
        Catch ex As Exception
            Logger.Error(ex, "手动接手原 PCL 失败")
            Try
                RunInUi(Sub() Hint("接手原 PCL 失败：" & ex.Message, HintType.Red))
            Catch
            End Try
            Return True
        End Try
    End Function

    ''' <summary>
    ''' 执行接手。IsManual 为 True 时允许覆盖已有 NSCL 文件，覆盖前备份到独立目录。
    ''' </summary>
    Private Function ExecuteTakeover(OldBaseInput As String, IsManual As Boolean) As TakeoverResult
        Dim Result As New TakeoverResult With {.SourceBase = OldBaseInput}
        Try
            Dim OldBase As String = AddSlash(OldBaseInput)
            Dim OldData As String = OldBase & "PCL\"
            Dim NewData As String = AddSlash(Paths.BaseThenName)
            If Not Directory.Exists(OldData) Then
                Result.Notice = "原 PCL 的 PCL 数据文件夹不存在：" & CleanPath(OldBase)
                Return Result
            End If
            If PathUtils.IsSame(OldData, NewData) Then
                Result.Notice = "原 PCL 与 NSCL 使用同一个数据文件夹，无需接手。"
                Return Result
            End If

            Dim NewSetupPath As String = NewData & "Setup.ini"
            Dim TargetSetupExisted As Boolean = File.Exists(NewSetupPath)
            Dim BackupRoot As String = Nothing
            If IsManual Then BackupRoot = NewData & "PCL-Takeover-Backup-" & Date.Now.ToString("yyyyMMdd-HHmmss")
            Dim Copied As Integer = 0

            '1. 本地配置与个性化文件。自动接手时只补缺，不覆盖 NSCL 已生成的文件。
            Dim SetupImported As Boolean = CopyFileWithBackup(OldData & "Setup.ini", NewSetupPath, IsManual, BackupRoot, "Data\Setup.ini") > 0
            Result.SetupImported = SetupImported
            For Each Name In {"Custom.xaml", "Logo.png", "hints.txt"}
                Copied += CopyFileWithBackup(OldData & Name, NewData & Name, IsManual, BackupRoot, "Data\" & Name)
            Next
            Copied += CopyDirectoryWithBackup(OldData & "Pictures\", NewData & "Pictures\", IsManual, BackupRoot, "Data\Pictures")
            Copied += CopyDirectoryWithBackup(OldData & "Musics\", NewData & "Musics\", IsManual, BackupRoot, "Data\Musics")
            Copied += CopyDirectoryWithBackup(OldData & "Help\", NewData & "Help\", IsManual, BackupRoot, "Data\Help")

            '2. %APPDATA%\PCL（自定义皮肤、EasyTier 缓存等）。
            Dim OldAppData As String = AddSlash(Paths.AppData & "PCL")
            Copied += CopyDirectoryWithBackup(OldAppData, AddSlash(Paths.AppDataThenName), IsManual, BackupRoot, "AppData")

            '3. 本地设置与游戏目录。若自动接手时 NSCL 已有 Setup.ini，不覆盖用户现有设置。
            Dim ShouldRewriteSetup As Boolean = IsManual OrElse Not TargetSetupExisted OrElse SetupImported
            If ShouldRewriteSetup Then
                Dim GameFolders As New List(Of String)
                Dim OldSelected As String = ReadIniFileValue(OldData & "Setup.ini", "LaunchFolderSelect")
                Dim Selected As String = ResolveGameFolder(OldSelected, OldBase)
                If Not String.IsNullOrEmpty(Selected) Then AddUniqueFolder(GameFolders, Selected)
                AddOldBaseGameFolders(GameFolders, OldBase)

                '若是第一次接手且旧 PCL 没有 Setup.ini，新建的 Setup.ini 只需要这两个键。
                IniClearCache("Setup")
                Dim ImportLines As New List(Of String)
                For i = 0 To GameFolders.Count - 1
                    ImportLines.Add(ImportFolderName & If(i = 0, "", " " & (i + 1)) & ">" & GameFolders(i))
                Next
                If String.IsNullOrEmpty(Selected) AndAlso GameFolders.Count > 0 Then Selected = GameFolders(0)
                Dim SelectedToWrite As String = ""
                If Not String.IsNullOrEmpty(Selected) Then SelectedToWrite = Selected.Replace(Paths.Base, "$")
                WriteIni("Setup", "LaunchFolderSelect", SelectedToWrite)
                WriteIni("Setup", "NSCLImportFolders", String.Join("|", ImportLines))
                Settings.ClearLocalCache()
                Result.GameFolders = GameFolders
                Result.SetupImported = True
            End If
            Result.CopiedFiles = Copied
            Result.Success = True
            Result.Notice = BuildNotice(Result)
            WriteTakeoverMarker(OldBase, Result, If(IsManual, "Manual", "Imported"))
        Catch ex As Exception
            Logger.Error(ex, "执行原 PCL 接手时出错")
            Result.Success = False
            Result.Notice = "接手原 PCL 时出错：" & ex.Message
        End Try
        Return Result
    End Function

    Private Function BuildNotice(Result As TakeoverResult) As String
        Dim Text As String = "已从原 PCL 接手设置与个性化资源"
        If Result.GameFolders.Count > 0 Then Text &= "，并关联了 " & Result.GameFolders.Count & " 个游戏目录"
        Text &= "；账号与登录缓存继续沿用。"
        Return Text
    End Function

    Private Sub WriteTakeoverMarker(OldBase As String, Result As TakeoverResult, Status As String)
        Try
            Dim Path As String = MarkerPath()
            WriteIni(Path, "Status", Status)
            WriteIni(Path, "Source", If(String.IsNullOrEmpty(OldBase), "", CleanPath(OldBase)))
            WriteIni(Path, "Time", Date.Now.ToString("yyyy-MM-dd HH:mm:ss"))
            WriteIni(Path, "SetupImported", Result.SetupImported.ToString())
            WriteIni(Path, "GameFolders", String.Join("|", Result.GameFolders))
        Catch ex As Exception
            Logger.Warn(ex, "写入 PCL 接手标记失败")
        End Try
    End Sub

#Region "定位原 PCL"

    ''' <summary>
    ''' 查找已安装/使用过的 PCL 根目录（其下存在名为 PCL 的数据文件夹）。
    ''' 先查同目录、进程、MuiCache 与快捷方式；都没有时才在常见文件夹与固定磁盘做有界扫描。
    ''' </summary>
    Private Function FindInstalledPclBase() As String
        '1. 当前目录旁边就有旧 PCL 数据：这种情况最常见，直接接手。
        If Directory.Exists(AddSlash(Paths.Base) & "PCL") Then Return AddSlash(Paths.Base)
        '2. 若 NSCL 被放在旧 PCL 的子文件夹或同级目录，也顺手检查父目录。
        Try
            Dim Parent As String = Path.GetDirectoryName(CleanPath(Paths.Base))
            If Not String.IsNullOrEmpty(Parent) AndAlso Directory.Exists(Parent & "\PCL\") Then Return AddSlash(Parent)
        Catch
        End Try

        Dim Candidates As New List(Of PclCandidate)
        _ScanVisitedCount = 0
        AddRunningProcessCandidates(Candidates)
        AddMuiCacheCandidates(Candidates)
        AddShortcutCandidates(Candidates)
        Dim Best As String = PickBestCandidate(Candidates)
        If Not String.IsNullOrEmpty(Best) Then Return Best

        '3. 常见目录与固定磁盘的有界扫描（后续命中即止）。
        Dim SearchStart As Long = GetTimeMs()
        ScanCommonFolders(Candidates, SearchStart)
        Best = PickBestCandidate(Candidates)
        If Not String.IsNullOrEmpty(Best) Then Return Best
        ScanFixedDrives(Candidates, SearchStart)
        Return PickBestCandidate(Candidates)
    End Function

    Private Sub AddRunningProcessCandidates(Candidates As List(Of PclCandidate))
        For Each ProcessName In {"Plain Craft Launcher 2", "PCL"}
            Try
                For Each ProcessItem As Process In Process.GetProcessesByName(ProcessName)
                    Try
                        Dim ExePath As String = ProcessItem.MainModule.FileName
                        If IsPclExecutable(ExePath) Then AddCandidate(Candidates, Path.GetDirectoryName(ExePath), 70, "running")
                    Catch
                    End Try
                Next
            Catch ex As Exception
                Logger.Warn(ex, "查找原 PCL 进程失败")
            End Try
        Next
    End Sub

    Private Sub AddMuiCacheCandidates(Candidates As List(Of PclCandidate))
        For Each KeyPath In {"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache",
                             "Software\Microsoft\Windows\Shell\MuiCache"}
            Try
                Using KeyItem As RegistryKey = Registry.CurrentUser.OpenSubKey(KeyPath, False)
                    If KeyItem Is Nothing Then Continue For
                    For Each ValueName As String In KeyItem.GetValueNames()
                        Dim ExePath As String = ExtractExePathFromMuiName(ValueName)
                        If String.IsNullOrEmpty(ExePath) OrElse Not File.Exists(ExePath) Then Continue For
                        If IsPclExecutable(ExePath) Then AddCandidate(Candidates, Path.GetDirectoryName(ExePath), 50, "MuiCache")
                    Next
                End Using
            Catch ex As Exception
                Logger.Warn(ex, "读取 MuiCache 查找原 PCL 失败")
            End Try
        Next
    End Sub

    Private Function ExtractExePathFromMuiName(ValueName As String) As String
        If String.IsNullOrEmpty(ValueName) Then Return Nothing
        Dim Index As Integer = ValueName.LastIndexOf(".exe", StringComparison.OrdinalIgnoreCase)
        If Index <= 0 Then Return Nothing
        Return ValueName.Substring(0, Index + 4).Trim(""""c)
    End Function

    Private Sub AddShortcutCandidates(Candidates As List(Of PclCandidate))
        Dim Roots As New List(Of String)
        For Each FolderKind In {Environment.SpecialFolder.DesktopDirectory,
                                Environment.SpecialFolder.CommonDesktopDirectory,
                                Environment.SpecialFolder.StartMenu,
                                Environment.SpecialFolder.CommonStartMenu}
            Try
                Dim FolderPath As String = Environment.GetFolderPath(FolderKind)
                If Not String.IsNullOrEmpty(FolderPath) AndAlso Directory.Exists(FolderPath) Then Roots.Add(FolderPath)
            Catch
            End Try
        Next
        Dim Pinned As String = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                            "Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar")
        If Directory.Exists(Pinned) Then Roots.Add(Pinned)

        Dim Seen As Integer = 0
        For Each RootPath In Roots
            Try
                For Each LinkPath In Directory.EnumerateFiles(RootPath, "*.lnk", SearchOption.AllDirectories)
                    Seen += 1
                    If Seen > 500 Then Return
                    Dim Target As String = ResolveShortcutTarget(LinkPath)
                    If String.IsNullOrEmpty(Target) OrElse Not File.Exists(Target) Then Continue For
                    If IsPclExecutable(Target) Then AddCandidate(Candidates, Path.GetDirectoryName(Target), 40, "shortcut")
                Next
            Catch ex As Exception
                Logger.Warn(ex, "扫描快捷方式查找原 PCL 失败：" & RootPath)
            End Try
        Next
    End Sub

    Private Function ResolveShortcutTarget(LinkPath As String) As String
        Dim Shell As Object = Nothing
        Dim Link As Object = Nothing
        Try
            Dim ShellType As Type = Type.GetTypeFromProgID("WScript.Shell")
            If ShellType Is Nothing Then Return Nothing
            Shell = Activator.CreateInstance(ShellType)
            Link = ShellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, Nothing, Shell, New Object() {LinkPath})
            If Link Is Nothing Then Return Nothing
            Dim Target As Object = Link.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, Nothing, Link, Nothing)
            Return If(Target Is Nothing, Nothing, CStr(Target).Trim(""""c))
        Catch ex As Exception
            Logger.Warn(ex, "解析快捷方式失败：" & LinkPath)
            Return Nothing
        Finally
            Try
                If Link IsNot Nothing Then Marshal.FinalReleaseComObject(Link)
            Catch
            End Try
            Try
                If Shell IsNot Nothing Then Marshal.FinalReleaseComObject(Shell)
            Catch
            End Try
        End Try
    End Function

    Private Function IsPclExecutable(ExePath As String) As Boolean
        Try
            If String.IsNullOrEmpty(ExePath) OrElse Not File.Exists(ExePath) Then Return False
            If PathUtils.IsSame(ExePath, PathExe) Then Return False
            Dim FileName As String = Path.GetFileName(ExePath)
            If FileName.StartsWithF("NS Craft Launcher", True) Then Return False

            Dim Info As FileVersionInfo = FileVersionInfo.GetVersionInfo(ExePath)
            Dim Identity As String = (Info.ProductName & "|" & Info.FileDescription & "|" & Info.OriginalFilename).ToLowerInvariant()
            If Identity.Contains("ns craft launcher") OrElse Identity.Contains("nscl") Then Return False
            If Identity.Contains("plain craft launcher") Then Return True
            If Identity.Contains("pcl") AndAlso FileName.ToLowerInvariant().Contains("pcl") Then Return True

            Dim LowerName As String = FileName.ToLowerInvariant()
            Dim LooksLikePclName As Boolean = LowerName.StartsWith("plain craft launcher") OrElse LowerName.StartsWith("pcl") OrElse LowerName.StartsWith("pcl2")
            If Not LooksLikePclName Then Return False
            '文件名像 PCL 但版本信息无法确认时，仍要求旁边有原 PCL 数据目录。
            Dim Folder As String = Path.GetDirectoryName(ExePath)
            Return Not String.IsNullOrEmpty(Folder) AndAlso Directory.Exists(Folder & "\PCL")
        Catch
            Return False
        End Try
    End Function

    Private Sub AddCandidate(Candidates As List(Of PclCandidate), BasePath As String, Priority As Integer, Source As String)
        Try
            If String.IsNullOrEmpty(BasePath) Then Return
            BasePath = AddSlash(BasePath)
            If Not Directory.Exists(BasePath & "PCL") Then Return '没有原 PCL 数据就没有可接手的本地内容
            For Each Item In Candidates
                If PathUtils.IsSame(Item.Base, BasePath) Then
                    If Priority > Item.Priority Then
                        Item.Priority = Priority
                        Item.Source = Source
                    End If
                    Return
                End If
            Next
            Candidates.Add(New PclCandidate With {.Base = BasePath, .Priority = Priority, .Source = Source})
        Catch
        End Try
    End Sub

    Private Function PickBestCandidate(Candidates As List(Of PclCandidate)) As String
        Dim Best As PclCandidate = Nothing
        Dim BestStamp As DateTime = DateTime.MinValue
        For Each Item In Candidates
            If Not Directory.Exists(Item.Base & "PCL\") Then Continue For
            Dim Stamp As DateTime = DateTime.MinValue
            Try
                Dim Setup As String = Item.Base & "PCL\Setup.ini"
                If File.Exists(Setup) Then Stamp = File.GetLastWriteTime(Setup)
                If Stamp = DateTime.MinValue Then Stamp = Directory.GetLastWriteTime(Item.Base & "PCL\")
            Catch
            End Try
            If Best Is Nothing OrElse Stamp > BestStamp OrElse (Stamp = BestStamp AndAlso Item.Priority > Best.Priority) Then
                Best = Item
                BestStamp = Stamp
            End If
        Next
        Return If(Best Is Nothing, Nothing, Best.Base)
    End Function

    Private Sub ScanCommonFolders(Candidates As List(Of PclCandidate), StartMs As Long)
        Dim UserProfile As String = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        Dim Folders As New List(Of String)
        For Each FolderKind In {Environment.SpecialFolder.DesktopDirectory,
                                Environment.SpecialFolder.MyDocuments,
                                Environment.SpecialFolder.CommonDesktopDirectory}
            Try
                Dim FolderPath As String = Environment.GetFolderPath(FolderKind)
                If Not String.IsNullOrEmpty(FolderPath) AndAlso Directory.Exists(FolderPath) Then Folders.Add(FolderPath)
            Catch
            End Try
        Next
        For Each Relative In {"Downloads", "OneDrive\Desktop", "OneDrive\Documents"}
            Try
                Dim FolderPath As String = Path.Combine(UserProfile, Relative)
                If Directory.Exists(FolderPath) Then Folders.Add(FolderPath)
            Catch
            End Try
        Next
        For Each FolderPath In Folders
            ScanDirectoryForPcl(FolderPath, 3, Candidates, StartMs)
        Next
    End Sub

    Private Sub ScanFixedDrives(Candidates As List(Of PclCandidate), StartMs As Long)
        Try
            Dim SystemRoot As String = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))
            For Each DriveItem As DriveInfo In DriveInfo.GetDrives()
                If DriveItem.DriveType <> DriveType.Fixed OrElse Not DriveItem.IsReady Then Continue For
                '系统盘只查常见用户目录，不扫全盘；其它固定盘扫描 3 层，足够覆盖常见的 D:\Games\...\PCL。
                If Not String.IsNullOrEmpty(SystemRoot) AndAlso
                   String.Equals(DriveItem.RootDirectory.FullName, SystemRoot, StringComparison.OrdinalIgnoreCase) Then Continue For
                ScanDirectoryForPcl(DriveItem.RootDirectory.FullName, 3, Candidates, StartMs)
                If PickBestCandidate(Candidates) IsNot Nothing Then Return
            Next
        Catch ex As Exception
            Logger.Warn(ex, "扫描固定磁盘查找原 PCL 失败")
        End Try
    End Sub

    Private Sub ScanDirectoryForPcl(DirectoryPath As String, RemainingDepth As Integer, Candidates As List(Of PclCandidate), StartMs As Long)
        Try
            If RemainingDepth < 0 OrElse _ScanVisitedCount > 2500 OrElse GetTimeMs() - StartMs > 1500 Then Return
            If String.IsNullOrEmpty(DirectoryPath) OrElse Not Directory.Exists(DirectoryPath) Then Return
            _ScanVisitedCount += 1
            For Each ExePath In Directory.EnumerateFiles(DirectoryPath, "*.exe", SearchOption.TopDirectoryOnly)
                If Not IsLikelyPclFileName(ExePath) Then Continue For
                If IsPclExecutable(ExePath) Then AddCandidate(Candidates, DirectoryPath, 30, "scan")
            Next
            If RemainingDepth = 0 Then Return
            For Each SubDir In Directory.EnumerateDirectories(DirectoryPath, "*", SearchOption.TopDirectoryOnly)
                Try
                    If (File.GetAttributes(SubDir) And FileAttributes.ReparsePoint) <> 0 Then Continue For
                    Dim Name As String = Path.GetFileName(SubDir).ToLowerInvariant()
                    If Name = "windows" OrElse Name = "$recycle.bin" OrElse Name = "system volume information" OrElse
                       Name = "program files" OrElse Name = "program files (x86)" OrElse Name = "programdata" OrElse
                       Name = "users" OrElse Name = "recovery" OrElse Name = "perflogs" OrElse Name = "config.msi" OrElse
                       Name = "msocache" OrElse Name = "node_modules" OrElse Name = ".git" Then Continue For
                    ScanDirectoryForPcl(SubDir, RemainingDepth - 1, Candidates, StartMs)
                    If GetTimeMs() - StartMs > 1500 Then Return
                Catch
                End Try
            Next
        Catch
        End Try
    End Sub

    Private Function IsLikelyPclFileName(ExePath As String) As Boolean
        Dim Name As String = Path.GetFileName(ExePath).ToLowerInvariant()
        Return Name.StartsWith("plain craft launcher") OrElse Name.StartsWith("pcl") OrElse Name.Contains("plain craft launcher")
    End Function

    Private Function ResolveDroppedPclBase(InputPath As String) As String
        Try
            If String.IsNullOrWhiteSpace(InputPath) Then Return Nothing
            Dim DroppedPath As String = InputPath.Trim().Trim(""""c)
            If Not File.Exists(DroppedPath) AndAlso Not Directory.Exists(DroppedPath) Then Return Nothing
            If DroppedPath.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) Then
                DroppedPath = ResolveShortcutTarget(DroppedPath)
                If String.IsNullOrEmpty(DroppedPath) Then Return Nothing
                DroppedPath = DroppedPath.Trim().Trim(""""c)
            End If
            If Directory.Exists(DroppedPath) Then
                Dim Clean As String = CleanPath(DroppedPath)
                If IO.Path.GetFileName(Clean).Equals("PCL", StringComparison.OrdinalIgnoreCase) AndAlso
                   File.Exists(Clean & "\Setup.ini") Then
                    Return AddSlash(IO.Path.GetDirectoryName(Clean))
                End If
                If File.Exists(Clean & "\Setup.ini") Then
                    '直接拖入的旧数据文件夹不叫 PCL 时无法可靠确认，继续检查程序名。
                End If
                If Directory.Exists(Clean & "\PCL") AndAlso (HasPclExecutable(Clean) OrElse File.Exists(Clean & "\PCL\Setup.ini")) Then
                    Return AddSlash(Clean)
                End If
                Return Nothing
            End If
            If Not File.Exists(DroppedPath) Then Return Nothing
            If Not IsPclExecutable(DroppedPath) Then
                '文件名被改过时，仍允许拖入位于已知 PCL 数据目录旁的程序。
                Dim BaseDir As String = IO.Path.GetDirectoryName(DroppedPath)
                Dim FileNameLower As String = IO.Path.GetFileName(DroppedPath).ToLowerInvariant()
                If Not (FileNameLower.Contains("pcl") OrElse FileNameLower.Contains("plain craft launcher")) OrElse
                   Not Directory.Exists(BaseDir & "\PCL") Then Return Nothing
            End If
            Dim OldBase As String = IO.Path.GetDirectoryName(DroppedPath)
            If Directory.Exists(OldBase & "\PCL") Then Return AddSlash(OldBase)
            Return Nothing
        Catch ex As Exception
            Logger.Warn(ex, "解析拖入的 PCL 路径失败：" & InputPath)
            Return Nothing
        End Try
    End Function

    Private Function HasPclExecutable(Folder As String) As Boolean
        Try
            For Each ExePath In Directory.EnumerateFiles(Folder, "*.exe", SearchOption.TopDirectoryOnly)
                If IsLikelyPclFileName(ExePath) AndAlso IsPclExecutable(ExePath) Then Return True
            Next
        Catch
        End Try
        Return False
    End Function

#End Region

#Region "游戏文件夹与文件复制"

    Private Function ResolveGameFolder(Value As String, OldBase As String) As String
        Try
            If String.IsNullOrWhiteSpace(Value) Then Return Nothing
            Dim Path As String = Value.Trim().Trim(""""c).Replace("$", OldBase)
            If Not IO.Path.IsPathRooted(Path) Then Path = IO.Path.Combine(OldBase, Path)
            Path = AddSlash(Path)
            If Directory.Exists(Path) Then Return Path
        Catch
        End Try
        Return Nothing
    End Function

    Private Sub AddOldBaseGameFolders(GameFolders As List(Of String), OldBase As String)
        '旧 PCL 的默认扫描：当前目录本身、当前目录下的 .minecraft、以及直属子文件夹。
        Try
            If Directory.Exists(OldBase & ".minecraft") Then AddUniqueFolder(GameFolders, AddSlash(OldBase & ".minecraft"))
            If Directory.Exists(OldBase & "versions") Then AddUniqueFolder(GameFolders, AddSlash(OldBase))
            Dim Count As Integer = 0
            For Each SubDir In Directory.EnumerateDirectories(OldBase, "*", SearchOption.TopDirectoryOnly)
                If Count >= 8 Then Exit For
                Try
                    Dim Name As String = IO.Path.GetFileName(SubDir)
                    If Directory.Exists(SubDir & "\versions") OrElse Name.Equals(".minecraft", StringComparison.OrdinalIgnoreCase) Then
                        AddUniqueFolder(GameFolders, AddSlash(SubDir))
                        Count += 1
                    End If
                Catch
                End Try
            Next
        Catch ex As Exception
            Logger.Warn(ex, "推断原 PCL 游戏文件夹失败")
        End Try
    End Sub

    Private Sub AddUniqueFolder(GameFolders As List(Of String), FolderPath As String)
        If String.IsNullOrEmpty(FolderPath) OrElse Not Directory.Exists(FolderPath) Then Return
        For Each Existing In GameFolders
            If PathUtils.IsSame(Existing, FolderPath) Then Return
        Next
        GameFolders.Add(FolderPath)
    End Sub

    Private Function ReadIniFileValue(FilePath As String, Key As String) As String
        Dim Value As String = Nothing
        Try
            If Not File.Exists(FilePath) Then Return Nothing
            For Each Line In File.ReadLines(FilePath)
                Dim Index As Integer = Line.IndexOf(":"c)
                If Index > 0 AndAlso Line.Substring(0, Index) = Key Then Value = Line.Substring(Index + 1)
            Next
        Catch ex As Exception
            Logger.Warn(ex, "读取旧 PCL 设置失败：" & FilePath)
        End Try
        Return Value
    End Function

    Private Function CopyFileWithBackup(Source As String, Target As String, Overwrite As Boolean, BackupRoot As String, RelativeName As String) As Integer
        Try
            If Not File.Exists(Source) Then Return 0
            If File.Exists(Target) Then
                If Not Overwrite Then Return 0
                If Not String.IsNullOrEmpty(BackupRoot) Then
                    Dim BackupPath As String = IO.Path.Combine(BackupRoot, RelativeName)
                    If Not File.Exists(BackupPath) Then
                        IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(BackupPath))
                        File.Copy(Target, BackupPath, True)
                    End If
                End If
            End If
            IO.Directory.CreateDirectory(IO.Path.GetDirectoryName(Target))
            File.Copy(Source, Target, True)
            Return 1
        Catch ex As Exception
            Logger.Warn(ex, "接手文件失败：" & Source & " → " & Target)
            Return 0
        End Try
    End Function

    Private Function CopyDirectoryWithBackup(SourceDir As String, TargetDir As String, Overwrite As Boolean, BackupRoot As String, RelativePrefix As String) As Integer
        Dim Count As Integer = 0
        Try
            If Not Directory.Exists(SourceDir) OrElse PathUtils.IsSame(SourceDir, TargetDir) Then Return 0
            IO.Directory.CreateDirectory(TargetDir)
            For Each SourceFile In Directory.GetFiles(SourceDir)
                Dim Name As String = IO.Path.GetFileName(SourceFile)
                Count += CopyFileWithBackup(SourceFile, IO.Path.Combine(TargetDir, Name), Overwrite, BackupRoot,
                                            IO.Path.Combine(RelativePrefix, Name))
            Next
            For Each SourceSubDir In Directory.GetDirectories(SourceDir)
                Try
                    If (File.GetAttributes(SourceSubDir) And FileAttributes.ReparsePoint) <> 0 Then Continue For
                    Dim Name As String = IO.Path.GetFileName(SourceSubDir)
                    Count += CopyDirectoryWithBackup(SourceSubDir, IO.Path.Combine(TargetDir, Name), Overwrite, BackupRoot,
                                                     IO.Path.Combine(RelativePrefix, Name))
                Catch ex As Exception
                    Logger.Warn(ex, "接手子文件夹失败：" & SourceSubDir)
                End Try
            Next
        Catch ex As Exception
            Logger.Warn(ex, "接手文件夹失败：" & SourceDir)
        End Try
        Return Count
    End Function

    Private Function CleanPath(Value As String) As String
        Dim FullPath As String = IO.Path.GetFullPath(Value)
        Dim Root As String = IO.Path.GetPathRoot(FullPath)
        If Not String.IsNullOrEmpty(Root) AndAlso
           String.Equals(FullPath.TrimEnd("\"c, "/"c), Root.TrimEnd("\"c, "/"c), StringComparison.OrdinalIgnoreCase) Then
            Return Root
        End If
        Return FullPath.TrimEnd("\"c, "/"c)
    End Function

    Private Function AddSlash(Value As String) As String
        If String.IsNullOrEmpty(Value) Then Return Value
        Dim FullPath As String = IO.Path.GetFullPath(Value)
        If FullPath.EndsWith("\"c) OrElse FullPath.EndsWith("/"c) Then Return FullPath
        Return FullPath & "\"
    End Function

#End Region

#Region "自检"

    ''' <summary>
    ''' CI/排障用：直接导入指定旧 PCL 根目录并写出结果 JSON，不启动窗口、不读取定位器。
    ''' </summary>
    Public Function TakeoverSmokeTest(OldBase As String, OutputPath As String) As Integer
        Dim Result As TakeoverResult = ExecuteTakeover(OldBase, False)
        Try
            Dim Payload As New Dictionary(Of String, Object) From {
                {"success", Result.Success},
                {"sourceBase", Result.SourceBase},
                {"setupImported", Result.SetupImported},
                {"copiedFiles", Result.CopiedFiles},
                {"gameFolders", Result.GameFolders},
                {"notice", Result.Notice},
                {"launchFolderSelect", ReadIniFileValue(Paths.BaseThenName & "Setup.ini", "LaunchFolderSelect")},
                {"importFolders", ReadIniFileValue(Paths.BaseThenName & "Setup.ini", "NSCLImportFolders")}
            }
            IO.File.WriteAllText(OutputPath, Newtonsoft.Json.JsonConvert.SerializeObject(Payload, Newtonsoft.Json.Formatting.Indented))
        Catch ex As Exception
            Logger.Warn(ex, "写入手动接手自检结果失败")
            Return CInt(ProcessReturnValues.Fail)
        End Try
        Return If(Result.Success, 0, CInt(ProcessReturnValues.Fail))
    End Function

    ''' <summary>
    ''' CI/排障用：通过一个快捷方式测试拖动入口的解析与自动定位，然后走一遍自动接手并输出 JSON。
    ''' 不启动窗口，不需要人工拖动。
    ''' </summary>
    Public Function TakeoverLocateSmokeTest(LinkPath As String, OutputPath As String) As Integer
        Dim Resolved As String = Nothing
        Try
            Resolved = ResolveDroppedPclBase(LinkPath)
        Catch ex As Exception
            Logger.Warn(ex, "接手自检解析快捷方式失败")
        End Try
        Try
            AutoTakeover()
        Catch ex As Exception
            Logger.Error(ex, "接手自检自动定位失败")
        End Try
        Dim Status As String = ReadIniFileValue(MarkerPath(), "Status")
        Dim Source As String = ReadIniFileValue(MarkerPath(), "Source")
        Dim Success As Boolean = Not String.IsNullOrEmpty(Resolved) AndAlso Status = "Imported" AndAlso
                                 Not String.IsNullOrEmpty(Source) AndAlso PathUtils.IsSame(AddSlash(Resolved), AddSlash(Source))
        Try
            Dim Payload As New Dictionary(Of String, Object) From {
                {"success", Success},
                {"resolvedBase", Resolved},
                {"markerStatus", Status},
                {"markerSource", Source},
                {"launchFolderSelect", ReadIniFileValue(Paths.BaseThenName & "Setup.ini", "LaunchFolderSelect")},
                {"importFolders", ReadIniFileValue(Paths.BaseThenName & "Setup.ini", "NSCLImportFolders")},
                {"takeoverNotice", TakeoverNotice}
            }
            IO.File.WriteAllText(OutputPath, Newtonsoft.Json.JsonConvert.SerializeObject(Payload, Newtonsoft.Json.Formatting.Indented))
        Catch ex As Exception
            Logger.Warn(ex, "写入手动接手自检结果失败")
            Return CInt(ProcessReturnValues.Fail)
        End Try
        Return If(Success, 0, CInt(ProcessReturnValues.Fail))
    End Function

#End Region

End Module
