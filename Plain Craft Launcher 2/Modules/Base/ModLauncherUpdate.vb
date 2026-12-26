Imports System.IO
Imports System.IO.Compression
Imports System.Net.Http
Imports System.Reflection
Imports System.Text.RegularExpressions
Imports System.Threading
Imports Newtonsoft.Json.Linq

''' <summary>
''' NS Craft Launcher 启动器更新。
''' 支持两个通道：本仓库的 NSCL 发布，以及 Meloong-Git/PCL 的官方最新正式版。
''' 开源版原先删除了更新器，这里重新实现检查、下载与退出时替换流程。
''' </summary>
Friend Module ModLauncherUpdate

    ''' <summary>
    ''' NSCL 版本标记；每次发布时把末尾序号递增，并同步发布标签 easier-x-pcl-&lt;序号&gt;。
    ''' “EasierX”和旧标签/资产名是为了让仍在使用旧版更新器的用户能无缝升级到 NSCL，属于兼容标识。
    ''' 发布时会写入程序集信息，下载后据此确认标签与二进制一致。
    ''' </summary>
    Friend Const ForkUpdateVersionStamp As String = "EasierX.3"
    Friend ReadOnly ForkUpdateVersion As Integer = ParseForkVersionStamp(ForkUpdateVersionStamp)
    Friend Const ForkRepository As String = "456123739/PCL"
    Friend Const ForkReleaseTagPrefix As String = "easier-x-pcl-"
    Friend Const ForkReleaseAsset As String = "PCL-Easier.zip"
    Friend Const OfficialRepository As String = "Meloong-Git/PCL"
    Private Const ApiRoot As String = "https://api.github.com/repos/"
    Private Const UserAgent As String = "PCL2/" & VersionBaseName
    Private Const MaxUpdatePackageSize As Long = 256L * 1024 * 1024
    Private Const MaxUpdateExecutableSize As Long = 200L * 1024 * 1024

    Private _isUpdateDownloading As Integer
    Private _isCheckingUpdate As Integer
    Private _pendingUpdateExe As String = ""
    Private _pendingUpdateSha256 As String = ""
    Private _restartAfterUpdate As Boolean

    ''' <summary>设置中“更新通道”的索引。</summary>
    Friend Function GetUpdateChannel() As Integer
        Try
            Return Settings.Get(Of Integer)("SystemUpdateChannel")
        Catch
            Return 0
        End Try
    End Function

    Friend Sub CheckByButton()
        If IsUpdateWaitingRestart Then
            HintUi("更新已下载完成，将在退出 NSCL 时自动安装。", HintType.Blue)
            Return
        End If
        If Volatile.Read(_isUpdateDownloading) = 1 OrElse Interlocked.CompareExchange(_isCheckingUpdate, 1, 0) = 1 Then
            HintUi("更新检查或下载正在进行中，请稍候……", HintType.Blue)
            Return
        End If
        RunInNewThread(
        Sub()
            Try
                If GetUpdateChannel() = 1 Then
                    CheckOfficialChannel()
                Else
                    CheckForkChannel(False)
                End If
            Catch ex As Exception
                Logger.Warn(ex, "检查启动器更新失败")
                HintUi($"检查更新失败：{ex.Message}", HintType.Red)
            Finally
                Interlocked.Exchange(_isCheckingUpdate, 0)
            End Try
        End Sub, "检查启动器更新", ThreadPriority.BelowNormal)
    End Sub

    ''' <summary>启动时按“启动器更新”设置自动检查 NSCL 更新；原版通道只能手动切换，避免静默换掉 NSCL。</summary>
    Friend Sub CheckOnStartup()
        If IsUpdateWaitingRestart OrElse GetUpdateChannel() <> 0 Then Return
        If Volatile.Read(_isUpdateDownloading) = 1 OrElse Interlocked.CompareExchange(_isCheckingUpdate, 1, 0) = 1 Then Return
        Dim Mode As Integer
        Try
            Mode = Settings.Get(Of Integer)("SystemSystemUpdate")
        Catch
            Interlocked.Exchange(_isCheckingUpdate, 0)
            Return
        End Try
        If Mode >= 2 Then
            Interlocked.Exchange(_isCheckingUpdate, 0)
            Return
        End If
        RunInNewThread(
        Sub()
            Try
                CheckForkChannel(Automatic:=(Mode = 0))
            Catch ex As Exception
                Logger.Warn(ex, "启动时检查 NSCL 更新失败")
            Finally
                Interlocked.Exchange(_isCheckingUpdate, 0)
            End Try
        End Sub, "启动时检查 NSCL 更新", ThreadPriority.BelowNormal)
    End Sub

    Private Sub CheckForkChannel(Automatic As Boolean)
        Dim ReleaseInfo = GetLatestForkRelease()
        If ReleaseInfo.ForkVersion <= ForkUpdateVersion Then
            If Not Automatic Then HintUi($"当前已是最新 NS Craft Launcher（版本 {ForkUpdateVersion}，基于 PCL {VersionBaseName}）。", HintType.Green)
            Return
        End If
        Dim Prompt As Action =
            Sub()
                If Automatic OrElse MyMsgBox($"发现 NS Craft Launcher 更新：{ReleaseInfo.Tag}{vbCrLf}当前版本：{ForkUpdateVersion}{vbCrLf}基于 PCL：{VersionBaseName}{vbCrLf}{vbCrLf}是否下载并安装？",
                                             "检查更新", "立即更新", "稍后") = 1 Then
                    StartUpdateDownload(ReleaseInfo, "NS Craft Launcher")
                End If
            End Sub
        RunInUi(Prompt)
    End Sub

    Private Sub CheckOfficialChannel()
        Dim Tag = GetLatestOfficialTag()
        Dim OfficialVersion As Version = Nothing
        If Not Version.TryParse(Tag.TrimStart("v"c, "V"c), OfficialVersion) Then
            Throw New Exception("无法识别原版 PCL 版本号：" & Tag)
        End If
        Dim Prompt As Action =
            Sub()
                If MyMsgBox($"原版 PCL 最新正式版：{Tag}{vbCrLf}当前运行：NS Craft Launcher（基于 PCL {VersionBaseName}）{vbCrLf}{vbCrLf}" &
                            "将下载官方最新正式版并覆盖当前程序。切换后 NSCL 功能将不再可用，回到 NSCL 需要重新下载发行版。是否继续？",
                            "切换到原版 PCL", "下载并切换", "取消", IsWarn:=True) = 1 Then
                    Dim ReleaseInfo As New PclUpdateReleaseInfo With {
                        .Tag = Tag,
                        .DownloadUrls = GetOfficialZipUrls(Tag),
                        .IsOfficial = True
                    }
                    StartUpdateDownload(ReleaseInfo, "原版 PCL")
                End If
            End Sub
        RunInUi(Prompt)
    End Sub

    Private Sub StartUpdateDownload(ReleaseInfo As PclUpdateReleaseInfo, ChannelName As String)
        If IsUpdateWaitingRestart Then
            HintUi("更新已经下载完成，将在退出 NSCL 时安装。", HintType.Blue)
            Return
        End If
        If Interlocked.CompareExchange(_isUpdateDownloading, 1, 0) = 1 Then
            HintUi("更新正在下载中，请稍候……", HintType.Blue)
            Return
        End If
        RunInNewThread(
        Sub()
            ' 更新文件必须放在 PCL 可执行文件同目录：管理员从 Program Files 运行时，
            ' %TEMP% 对普通用户可写，不能让等待提权替换的文件落在那里。
            Dim InstallFolder = IO.Path.GetDirectoryName(PathExe)
            Dim UpdateToken = Guid.NewGuid().ToString("N")
            Dim ZipPath = IO.Path.Combine(InstallFolder, ".pcl-update-" & UpdateToken & ".zip")
            Dim NewExePath = IO.Path.Combine(InstallFolder, ".pcl-update-" & UpdateToken & ".exe")
            Try
                EnsureExeDirectoryWritable()
                HintUi($"正在下载{ChannelName}更新：{ReleaseInfo.Tag}", HintType.Blue)
                If File.Exists(ZipPath) Then File.Delete(ZipPath)
                If File.Exists(NewExePath) Then File.Delete(NewExePath)
                NetDownloadByLoader(ReleaseInfo.DownloadUrls, ZipPath)
                If (New FileInfo(ZipPath)).Length > MaxUpdatePackageSize Then
                    Throw New Exception("下载的更新包过大，已拒绝解压。")
                End If
                If ReleaseInfo.ExpectedSize > 0 AndAlso (New FileInfo(ZipPath)).Length <> ReleaseInfo.ExpectedSize Then
                    Throw New Exception("下载的更新包大小与发布信息不一致。")
                End If
                If Not String.IsNullOrEmpty(ReleaseInfo.ExpectedSha256) Then
                    Dim ActualHash = CryptographyUtils.ComputeFileHash(ZipPath, CryptographyUtils.HashMethod.Sha256)
                    If Not String.Equals(ActualHash, ReleaseInfo.ExpectedSha256, StringComparison.OrdinalIgnoreCase) Then
                        Throw New Exception("下载的更新包 SHA256 与发布信息不一致。")
                    End If
                End If
                Dim RequiredForkVersion = If(ReleaseInfo.IsOfficial, 0, ReleaseInfo.ForkVersion)
                Dim RequiredOfficialVersion = If(ReleaseInfo.IsOfficial, ReleaseInfo.Tag.TrimStart("v"c, "V"c), "")
                ExtractPclExecutable(ZipPath, NewExePath, RequiredForkVersion, RequiredOfficialVersion)
                '记录已验证文件的哈希，供 --update 子进程在等待旧实例退出后、真正替换前再次核对，避免暂存文件被替换的竞态。
                _pendingUpdateSha256 = CryptographyUtils.ComputeFileHash(NewExePath, CryptographyUtils.HashMethod.Sha256)
                _pendingUpdateExe = NewExePath
                IsUpdateWaitingRestart = True
                RunInUi(
                Sub()
                    If ReleaseInfo.IsOfficial Then
                        Try
                            Settings.Set("SystemUpdateChannel", 0)
                        Catch
                        End Try
                    End If
                    If MyMsgBox($"{ChannelName} 更新 {ReleaseInfo.Tag} 已下载完成。{vbCrLf}是否立即重启以完成更新？",
                                "更新", "立即重启", "稍后") = 1 Then
                        If HasDownloadingTask() AndAlso
                           MyMsgBox("仍有下载任务正在进行，立即重启将中断下载，是否仍要重启？", "更新", "仍要重启", "稍后", IsWarn:=True) = 2 Then
                            Hint("更新将在退出 NSCL 时自动安装。", HintType.Green)
                            Return
                        End If
                        _restartAfterUpdate = True
                        FrmMain.EndProgram(False)
                    Else
                        Hint("更新将在退出 NSCL 时自动安装。", HintType.Green)
                    End If
                End Sub)
            Catch ex As Exception
                Logger.Warn(ex, "下载启动器更新失败")
                HintUi($"下载启动器更新失败：{ex.Message}", HintType.Red)
            Finally
                Try
                    If File.Exists(ZipPath) Then File.Delete(ZipPath)
                Catch
                End Try
                If Not IsUpdateWaitingRestart Then
                    Try
                        If File.Exists(NewExePath) Then File.Delete(NewExePath)
                    Catch
                    End Try
                End If
                Interlocked.Exchange(_isUpdateDownloading, 0)
            End Try
        End Sub, "下载启动器更新", ThreadPriority.BelowNormal)
    End Sub

    ''' <summary>清理上次下载更新时遗留的临时文件；不会清理用于手动回退的 .update-backup。</summary>
    Friend Sub CleanupStaleUpdateFiles()
        Try
            Dim InstallFolder = IO.Path.GetDirectoryName(PathExe)
            If String.IsNullOrEmpty(InstallFolder) OrElse Not Directory.Exists(InstallFolder) Then Return
            For Each FilePath In Directory.GetFiles(InstallFolder, ".pcl-update-*")
                Try
                    File.Delete(FilePath)
                Catch
                End Try
            Next
        Catch
        End Try
    End Sub

    Private Sub EnsureExeDirectoryWritable()
        Dim Folder = IO.Path.GetDirectoryName(PathExe)
        If String.IsNullOrEmpty(Folder) Then Throw New Exception("无法确定当前 NSCL 所在目录。")
        Dim Probe = IO.Path.Combine(Folder, ".pcl-update-write-test-" & Guid.NewGuid().ToString("N"))
        Try
            File.WriteAllBytes(Probe, New Byte() {0})
        Catch ex As Exception
            Throw New Exception("当前 NSCL 所在目录没有写入权限，请以管理员身份运行后再更新。", ex)
        Finally
            Try
                If File.Exists(Probe) Then File.Delete(Probe)
            Catch
            End Try
        End Try
    End Sub

    ''' <summary>由 --update 子进程调用：等旧进程退出后替换可执行文件，并可重新启动。</summary>
    Public Sub ReplaceExecutable(ProcessId As Integer, OldFileName As String, NewFileName As String, TriggerRestart As Boolean, ExpectedSha256 As String)
        Try
            If ProcessId <= 0 Then Throw New Exception("更新参数中的进程号无效。")
            If Not Regex.IsMatch(If(ExpectedSha256, ""), "^[0-9a-fA-F]{64}$") Then Throw New Exception("更新参数中的文件校验值无效。")
            Dim CurrentExe = PathUtils.ToShortPath(Process.GetCurrentProcess().MainModule.FileName)
            If Not String.Equals(PathUtils.ToShortPath(OldFileName), CurrentExe, StringComparison.OrdinalIgnoreCase) Then
                Throw New Exception("更新参数中的旧程序路径不是当前正在运行的 NSCL。")
            End If
            If Not File.Exists(OldFileName) Then Throw New Exception("找不到要替换的旧版 NSCL：" & OldFileName)
            If Not File.Exists(NewFileName) Then Throw New Exception("找不到已下载的新版 NSCL：" & NewFileName)
            Dim OldFolder = PathUtils.ForCompare(PathUtils.ToShortPath(IO.Path.GetDirectoryName(OldFileName)))
            Dim NewFolder = PathUtils.ForCompare(PathUtils.ToShortPath(IO.Path.GetDirectoryName(NewFileName)))
            If Not String.Equals(OldFolder, NewFolder, StringComparison.OrdinalIgnoreCase) Then
                Throw New Exception("更新文件必须与 NSCL 位于同一目录。")
            End If
            Dim NewName = IO.Path.GetFileName(NewFileName)
            If Not Regex.IsMatch(NewName, "^\.pcl-update-[0-9a-fA-F]{32}\.exe$") Then
                Throw New Exception("更新文件名称不符合约定。")
            End If
            Dim NewInfo As FileVersionInfo = FileVersionInfo.GetVersionInfo(NewFileName)
            If Not (If(NewInfo.ProductName, "")).StartsWithF("Plain Craft Launcher", True) Then
                Throw New Exception("待替换的新文件不是 NSCL。")
            End If
            Try
                Using OldProcess As Process = Process.GetProcessById(ProcessId)
                    If Not OldProcess.WaitForExit(60000) Then
                        Throw New Exception($"等待旧版启动器退出超时（PID {ProcessId}）。")
                    End If
                End Using
            Catch ex As ArgumentException
                '旧进程已经退出
            End Try
            Dim ActualSha256 = CryptographyUtils.ComputeFileHash(NewFileName, CryptographyUtils.HashMethod.Sha256)
            If Not String.Equals(ActualSha256, ExpectedSha256, StringComparison.OrdinalIgnoreCase) Then
                Throw New Exception("等待旧版退出期间，待替换的更新文件校验值发生了变化，已取消替换。")
            End If
            Dim OldBackup = OldFileName & ".update-backup"
            Try
                If File.Exists(OldBackup) Then File.Delete(OldBackup)
            Catch ex As Exception
                Throw New Exception("无法清理旧的更新备份：" & ex.Message, ex)
            End Try
            Try
                File.Move(OldFileName, OldBackup)
            Catch ex As Exception
                Throw New Exception("无法移开正在运行的旧版 NSCL，更新未应用：" & ex.Message, ex)
            End Try
            Try
                '新文件与 PCL 在同一目录（同一卷），移动是原子替换，避免复制中断留下半个可执行文件。
                File.Move(NewFileName, OldFileName)
            Catch ex As Exception
                Try
                    If File.Exists(OldFileName) Then File.Delete(OldFileName)
                    File.Move(OldBackup, OldFileName)
                Catch restoreEx As Exception
                    Throw New Exception($"替换新版本失败：{ex.Message}；恢复旧版本也失败：{restoreEx.Message}", ex)
                End Try
                Throw New Exception("替换新版本失败，已恢复旧版本：" & ex.Message, ex)
            End Try
            If TriggerRestart Then
                '--update 子进程没有初始化主窗口与日志，直接使用 Process.Start 启动新版本。
                Dim StartInfo As New ProcessStartInfo(OldFileName) With {
                    .WorkingDirectory = IO.Path.GetDirectoryName(OldFileName),
                    .UseShellExecute = True
                }
                Process.Start(StartInfo)
            End If
        Catch ex As Exception
            MsgBox("应用更新失败：" & ex.Message, MsgBoxStyle.Critical, "NSCL 更新")
        End Try
    End Sub

    ''' <summary>由即将退出的旧实例调用，启动 --update 子进程。</summary>
    Public Sub RestartForUpdate(TriggerRestartAndByEnd As Boolean)
        Try
            If String.IsNullOrEmpty(_pendingUpdateExe) OrElse Not File.Exists(_pendingUpdateExe) OrElse
               Not Regex.IsMatch(If(_pendingUpdateSha256, ""), "^[0-9a-fA-F]{64}$") Then
                Logger.Warn("自动更新：未找到已下载的新版本文件，跳过更新")
                Return
            End If
            Dim ShouldRestart = TriggerRestartAndByEnd OrElse _restartAfterUpdate
            '参数中的路径也转换为 8.3 短路径，避免旧进程命令行无法稳定处理长中文路径。
            Dim ShortExe = PathUtils.ToShortPath(PathExe)
            Dim ShortPending = PathUtils.ToShortPath(_pendingUpdateExe)
            Dim Args = $"--update {Process.GetCurrentProcess().Id} ""{ShortExe}"" ""{ShortPending}"" {If(ShouldRestart, "true", "false")} {_pendingUpdateSha256}"
            StartProcess(PathExe, Args)
            Logger.Info("已启动更新进程，等待当前实例退出")
        Catch ex As Exception
            Logger.Error(ex, "启动自动更新进程失败")
        End Try
    End Sub

    Private Function GetLatestForkRelease() As PclUpdateReleaseInfo
        Dim AllReleases As New List(Of PclUpdateReleaseInfo)
        Dim ApiOk As Boolean = False
        Try
            For PageNumber = 1 To 5
                Dim ApiUrl = $"{ApiRoot}{ForkRepository}/releases?per_page=100&page={PageNumber}"
                Dim Releases = CType(GetGitHubJson(ApiUrl), JArray)
                If Releases.Count = 0 Then Exit For
                For Each Token As JToken In Releases
                    Dim Item = TryCast(Token, JObject)
                    If Item Is Nothing Then Continue For
                    Dim IsDraft As Boolean = False
                    Dim IsPrerelease As Boolean = False
                    Boolean.TryParse(If(TryCast(Item("draft"), JValue)?.ToString(), ""), IsDraft)
                    Boolean.TryParse(If(TryCast(Item("prerelease"), JValue)?.ToString(), ""), IsPrerelease)
                    If IsDraft OrElse IsPrerelease Then Continue For
                    Dim Tag = If(TryCast(Item("tag_name"), JValue)?.ToString(), "")
                    Dim ForkVersion As Integer
                    If Not TryParseForkTag(Tag, ForkVersion) Then Continue For
                    Dim Info As New PclUpdateReleaseInfo With {
                        .Tag = Tag,
                        .ForkVersion = ForkVersion
                    }
                    Dim Assets = TryCast(Item("assets"), JArray)
                    If Assets IsNot Nothing Then
                        For Each AssetToken As JToken In Assets
                            Dim Asset = TryCast(AssetToken, JObject)
                            If Asset Is Nothing Then Continue For
                            Dim Name = If(TryCast(Asset("name"), JValue)?.ToString(), "")
                            Dim Url = If(TryCast(Asset("browser_download_url"), JValue)?.ToString(), "")
                            If String.Equals(Name, ForkReleaseAsset, StringComparison.OrdinalIgnoreCase) AndAlso Url <> "" Then
                                Info.HasAsset = True
                                Info.DownloadUrls.Add(Url)
                                Dim Size As Long = 0
                                If Long.TryParse(If(TryCast(Asset("size"), JValue)?.ToString(), ""), Size) AndAlso Size > 0 Then Info.ExpectedSize = Size
                                Dim Digest = If(TryCast(Asset("digest"), JValue)?.ToString(), "")
                                If Digest.StartsWithF("sha256:", True) Then Info.ExpectedSha256 = Digest.Substring(7)
                                Exit For
                            End If
                        Next
                    End If
                    AllReleases.Add(Info)
                Next
                If Releases.Count < 100 Then Exit For
            Next
            ApiOk = True
        Catch ex As Exception
            Logger.Warn(ex, "通过 GitHub API 获取 NSCL 发布失败，尝试读取发布页")
        End Try
        If ApiOk Then
            If AllReleases.Count = 0 Then Throw New Exception("本仓库尚未发布任何正式 NSCL 更新。")
            Dim Latest = AllReleases.OrderByDescending(Function(Item) Item.ForkVersion).First()
            If Latest.ForkVersion > ForkUpdateVersion AndAlso Not Latest.HasAsset Then
                Throw New Exception($"最新 NSCL 发布 {Latest.Tag} 尚未上传 {ForkReleaseAsset}。")
            End If
            Return Latest
        End If

        Dim LatestTag = GetLatestTagByRedirect($"https://github.com/{ForkRepository}/releases/latest")
        Dim Version As Integer
        If Not TryParseForkTag(LatestTag, Version) Then Throw New Exception("无法识别 NSCL 发布标签：" & LatestTag)
        Return New PclUpdateReleaseInfo With {
            .Tag = LatestTag,
            .ForkVersion = Version,
            .HasAsset = True,
            .DownloadUrls = New List(Of String) From {
                $"https://github.com/{ForkRepository}/releases/download/{Uri.EscapeDataString(LatestTag)}/{ForkReleaseAsset}"
            }
        }
    End Function

    Private Function GetLatestOfficialTag() As String
        Try
            Dim Info = GetGitHubJson($"{ApiRoot}{OfficialRepository}/releases/latest")
            Dim Tag = If(TryCast(Info("tag_name"), JValue)?.ToString(), "").Trim()
            If Tag <> "" Then Return Tag
        Catch ex As Exception
            Logger.Warn(ex, "通过 GitHub API 获取原版 PCL 发布失败，尝试读取发布页")
        End Try
        Return GetLatestTagByRedirect($"https://github.com/{OfficialRepository}/releases/latest")
    End Function

    Private Function GetGitHubJson(Url As String) As JToken
        Using Handler As New HttpClientHandler With {.AllowAutoRedirect = True}
            Using Client As New HttpClient(Handler) With {.Timeout = TimeSpan.FromSeconds(20)}
                Using Request As New HttpRequestMessage(HttpMethod.Get, Url)
                    Request.Headers.TryAddWithoutValidation("User-Agent", UserAgent)
                    Request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json")
                    Using Response As HttpResponseMessage = Client.SendAsync(Request).Result
                        Dim Body = Response.Content.ReadAsStringAsync().Result
                        If Not Response.IsSuccessStatusCode Then
                            Throw New Exception($"GitHub API 返回 HTTP {CInt(Response.StatusCode)}")
                        End If
                        Return JToken.Parse(Body)
                    End Using
                End Using
            End Using
        End Using
    End Function

    Private Function GetLatestTagByRedirect(Url As String) As String
        Using Handler As New HttpClientHandler With {.AllowAutoRedirect = True}
            Using Client As New HttpClient(Handler) With {.Timeout = TimeSpan.FromSeconds(20)}
                Using Request As New HttpRequestMessage(HttpMethod.Get, Url)
                    Request.Headers.TryAddWithoutValidation("User-Agent", UserAgent)
                    Using Response As HttpResponseMessage = Client.SendAsync(Request, HttpCompletionOption.ResponseHeadersRead).Result
                        If Not Response.IsSuccessStatusCode Then Throw New Exception($"GitHub 发布页返回 HTTP {CInt(Response.StatusCode)}")
                        Dim FinalUrl = If(Response.RequestMessage?.RequestUri?.AbsoluteUri, "")
                        Dim Mark = "/releases/tag/"
                        Dim Index = FinalUrl.LastIndexOf(Mark, StringComparison.OrdinalIgnoreCase)
                        If Index < 0 Then Throw New Exception("该仓库尚未发布可用版本，或无法从发布页地址识别版本号。")
                        Return Uri.UnescapeDataString(FinalUrl.Substring(Index + Mark.Length))
                    End Using
                End Using
            End Using
        End Using
    End Function

    Private Function TryParseForkTag(Tag As String, ByRef Version As Integer) As Boolean
        Version = 0
        If Not Tag.StartsWithF(ForkReleaseTagPrefix, True) Then Return False
        Return Integer.TryParse(Tag.Substring(ForkReleaseTagPrefix.Length), Version) AndAlso Version > 0
    End Function

    Private Function ParseForkVersionStamp(Stamp As String) As Integer
        If String.IsNullOrEmpty(Stamp) Then Return 0
        Dim Index = Stamp.LastIndexOf("."c)
        Dim Value As Integer
        If Index >= 0 AndAlso Integer.TryParse(Stamp.Substring(Index + 1), Value) AndAlso Value > 0 Then Return Value
        Return 0
    End Function

    Private Function GetOfficialZipUrls(Tag As String) As List(Of String)
        Dim Ref = If(String.IsNullOrWhiteSpace(Tag), "main", Tag)
        Dim FileName = Uri.EscapeDataString("最新正式版.zip")
        Return New List(Of String) From {
            $"https://raw.githubusercontent.com/{OfficialRepository}/{Uri.EscapeDataString(Ref)}/{FileName}",
            $"https://github.com/{OfficialRepository}/raw/{Uri.EscapeDataString(Ref)}/{FileName}"
        }
    End Function

    Private Function ExtractPclExecutable(ZipPath As String, TargetPath As String, RequiredForkVersion As Integer, RequiredOfficialVersion As String) As String
        Using Archive As ZipArchive = ZipFile.OpenRead(ZipPath)
            Dim Entry As ZipArchiveEntry = Nothing
            For Each Candidate As ZipArchiveEntry In Archive.Entries
                If String.Equals(Candidate.Name, "NS Craft Launcher.exe", StringComparison.OrdinalIgnoreCase) OrElse
                   String.Equals(Candidate.Name, "Plain Craft Launcher 2.exe", StringComparison.OrdinalIgnoreCase) Then
                    Entry = Candidate
                    Exit For
                End If
            Next
            If Entry Is Nothing Then
                For Each Candidate As ZipArchiveEntry In Archive.Entries
                    If Candidate.Name.EndsWithF(".exe", True) AndAlso
                       Candidate.Name.IndexOf("PCLPatcher", StringComparison.OrdinalIgnoreCase) < 0 Then
                        Entry = Candidate
                        Exit For
                    End If
                Next
            End If
            If Entry Is Nothing Then Throw New Exception("更新包中没有找到启动器可执行文件。")
            If Entry.Length > MaxUpdateExecutableSize Then Throw New Exception("更新包中的可执行文件过大，已拒绝解压。")
            If File.Exists(TargetPath) Then File.Delete(TargetPath)
            Using Source As Stream = Entry.Open()
                Using Target As New FileStream(TargetPath, FileMode.Create, FileAccess.Write, FileShare.None)
                    Dim Buffer(81919) As Byte
                    Dim Total As Long = 0
                    Do
                        Dim ReadCount = Source.Read(Buffer, 0, Buffer.Length)
                        If ReadCount <= 0 Then Exit Do
                        Total += ReadCount
                        If Total > MaxUpdateExecutableSize Then Throw New Exception("更新包中的可执行文件解压后过大，已拒绝写入。")
                        Target.Write(Buffer, 0, ReadCount)
                    Loop
                End Using
            End Using
        End Using
        Dim Info As FileVersionInfo = FileVersionInfo.GetVersionInfo(TargetPath)
        Dim ProductName = If(Info.ProductName, "")
        If Not (ProductName.StartsWithF("Plain Craft Launcher", True) OrElse ProductName.StartsWithF("NS Craft Launcher", True)) Then
            Throw New Exception("下载到的程序不是可识别的 NSCL / PCL：" & ProductName)
        End If
        If RequiredForkVersion > 0 Then
            Dim ExpectedStamp = "EasierX." & RequiredForkVersion
            Dim ProductVersion = If(Info.ProductVersion, "")
            If Not ProductVersion.StartsWithF(ExpectedStamp, True) OrElse
               (ProductVersion.Length > ExpectedStamp.Length AndAlso Char.IsDigit(ProductVersion(ExpectedStamp.Length))) Then
                Throw New Exception($"下载的 NSCL 程序版本标记与发布标签不一致（需要 {ExpectedStamp}，实际 {ProductVersion}）。")
            End If
        End If
        If Not String.IsNullOrEmpty(RequiredOfficialVersion) Then
            Dim ExpectedVersion As Version = Nothing
            Dim ActualVersion As Version = Nothing
            If Not Version.TryParse(RequiredOfficialVersion.Trim(), ExpectedVersion) OrElse
               Not Version.TryParse(If(Info.FileVersion, "").Trim(), ActualVersion) OrElse
               Not VersionEqualsPadded(ExpectedVersion, ActualVersion) Then
                Throw New Exception($"下载的原版 PCL 文件版本与发布标签不一致（需要 {RequiredOfficialVersion}，实际 {Info.FileVersion}）。")
            End If
        End If
        Return ProductName
    End Function

    Private Function VersionEqualsPadded(ExpectedVersion As Version, ActualVersion As Version) As Boolean
        Dim Pad = Function(Value As Version) As Version
                      Return New Version(
                          Math.Max(0, Value.Major),
                          Math.Max(0, Value.Minor),
                          Math.Max(0, Value.Build),
                          Math.Max(0, Value.Revision))
                  End Function
        Return Pad(ExpectedVersion) = Pad(ActualVersion)
    End Function

    ''' <summary>确保缓存目录中有一份最新原版 PCL 可执行文件，供整合包导出等使用。</summary>
    Friend Function EnsureLatestOfficialExecutable(TargetBuildType As BuildTypes, Loader As LoaderBase) As String
        If TargetBuildType <> BuildTypes.Release Then
            Throw New Exception("原版通道只提供最新正式版 PCL，不能用于下载其它构建类型。")
        End If
        Dim Tag = GetLatestOfficialTag()
        Dim VersionText = Tag.TrimStart("v"c, "V"c)
        Dim ZipPath = PathTemp & "OfficialPCL-" & Guid.NewGuid().ToString("N") & ".zip"
        Dim TargetPath = PathTemp & "OfficialPCL-" & CInt(TargetBuildType) & "-" & Guid.NewGuid().ToString("N") & ".exe"
        Dim Urls = GetOfficialZipUrls(Tag)
        Try
            NetDownloadByLoader(Urls, ZipPath, Loader)
            ExtractPclExecutable(ZipPath, TargetPath, 0, VersionText)
            Return TargetPath
        Finally
            Try
                If File.Exists(ZipPath) Then File.Delete(ZipPath)
            Catch
            End Try
        End Try
    End Function

    Private Sub HintUi(Message As String, Type As HintType)
        RunInUi(Sub() Hint(Message, Type))
    End Sub

End Module

Friend Class PclUpdateReleaseInfo
    Public Property Tag As String = ""
    Public Property ForkVersion As Integer
    Public Property DownloadUrls As List(Of String) = New List(Of String)
    Public Property HasAsset As Boolean
    Public Property ExpectedSize As Long
    Public Property ExpectedSha256 As String = ""
    Public Property IsOfficial As Boolean
End Class
