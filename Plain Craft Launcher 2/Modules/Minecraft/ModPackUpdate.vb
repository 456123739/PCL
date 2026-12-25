Imports System.Collections.Concurrent
Imports System.Threading
Imports PCLCS.IncrementalUpdate

''' <summary>
''' 一次更新请求。LocalFile 与 OnlineVersion 二选一。
''' </summary>
Public Class UpdateRequest
    Public Property Instance As McInstance
    Public Property LocalFile As String
    Public Property OnlineProject As ResourceProject
    Public Property OnlineVersion As ResourceVersion
    Public ReadOnly Property IsOnline As Boolean
        Get
            Return OnlineVersion IsNot Nothing
        End Get
    End Property
End Class

''' <summary>
''' 一次更新分析的结果。Package 的生命周期由会话持有，界面释放会话时一起释放。
''' </summary>
Public Class UpdateSession
    Implements IDisposable

    Public ReadOnly Request As UpdateRequest
    Public ReadOnly Instance As McInstance
    Public ReadOnly Package As UpdatePackage
    Public Property Policies As UpdatePolicySet
    Public Property Plan As UpdatePlan
    Public Property LastReport As ApplyReport
    ''' <summary>应用任务运行期间由任务持有生命周期，切换页面不得提前释放更新包。</summary>
    Public Property KeepAlive As Boolean = False

    Public Sub New(Request As UpdateRequest, Package As UpdatePackage, Policies As UpdatePolicySet, Plan As UpdatePlan)
        Me.Request = Request
        Me.Instance = Request.Instance
        Me.Package = Package
        Me.Policies = Policies
        Me.Plan = Plan
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        Package?.Dispose()
    End Sub
End Class

''' <summary>
''' 实例整合包的增量更新：请求路由、在线/本地解析、计划与 PCL 下载器适配。
''' </summary>
Public Module ModPackUpdate

    Public OnlineTarget As McInstance = Nothing
    Private PendingRequest As UpdateRequest = Nothing
    Private ReadOnly PendingLock As New Object()
    Private ReadOnly NativeLock As New Object()
    Private NativeReady As Boolean = False
    Private ReadOnly CurseForgeCache As New ConcurrentDictionary(Of Long, CurseForgeResolvedFile)

    ''' <summary>打开“在线选择整合包”流程。目标实例会保留到用户选中某个版本或主动取消。</summary>
    Public Sub OpenOnlinePicker(Instance As McInstance)
        If Instance Is Nothing Then
            Hint("请先选择一个 Minecraft 版本！", HintType.Red)
            Return
        End If
        If McInstanceLock.IsLocked(Instance) Then
            Hint("该版本正在被修改，请稍后再试！", HintType.Red)
            Return
        End If
        ClearPending()
        OnlineTarget = Instance
        RunInUi(
        Sub()
            PageResource.TargetInstance = Instance
            PageResource.TargetName = Nothing
            FrmMain.PageChange(FormMain.PageType.Download, FormMain.PageSubType.DownloadPack)
            FrmDownloadPack?.Content?.ApplyTargetInstance(Instance)
        End Sub)
    End Sub

    ''' <summary>用户在版本列表中选中了一个包版本：回到更新页并开始分析。</summary>
    Public Sub SubmitOnline(Project As ResourceProject, Version As ResourceVersion)
        Dim Target = OnlineTarget
        OnlineTarget = Nothing
        If Target Is Nothing Then
            Hint("请从版本设置的「更新」页进入在线整合包选择流程。", HintType.Red)
            Return
        End If
        If Version Is Nothing OrElse Project Is Nothing OrElse (Project.Types And ResourceTypes.ModPack) <> ResourceTypes.ModPack Then
            Hint("没有选择有效的整合包版本！", HintType.Red)
            Return
        End If
        If McInstanceLock.IsLocked(Target) Then
            Hint("该版本正在被修改，请稍后再试！", HintType.Red)
            Return
        End If
        SetPending(New UpdateRequest With {.Instance = Target, .OnlineProject = Project, .OnlineVersion = Version})
        NavigateToUpdate(Target)
    End Sub

    ''' <summary>本地更新包入口（选择文件、拖放都会走到这里）。</summary>
    Public Sub SubmitLocal(Instance As McInstance, FilePath As String)
        If Instance Is Nothing Then
            Hint("请先选择一个 Minecraft 版本！", HintType.Red)
            Return
        End If
        If String.IsNullOrEmpty(FilePath) OrElse Not FileUtils.Exists(FilePath) Then
            Hint("更新包文件不存在：" & FilePath, HintType.Red)
            Return
        End If
        Dim Extension = PathUtils.GetExtension(FilePath)
        If Not {"eapack", "mrpack", "zip"}.Contains(Extension) Then
            Hint("更新包仅支持 .eapack、.mrpack 或整合包 ZIP！", HintType.Red)
            Return
        End If
        If McInstanceLock.IsLocked(Instance) Then
            Hint("该版本正在被修改，请稍后再试！", HintType.Red)
            Return
        End If
        OnlineTarget = Nothing
        SetPending(New UpdateRequest With {.Instance = Instance, .LocalFile = FilePath})
        NavigateToUpdate(Instance)
    End Sub

    Public Sub ClearOnlineTarget()
        OnlineTarget = Nothing
    End Sub

    Public Sub ClearPending()
        SyncLock PendingLock
            PendingRequest = Nothing
        End SyncLock
    End Sub

    Public Function TakePending() As UpdateRequest
        SyncLock PendingLock
            Dim Result = PendingRequest
            PendingRequest = Nothing
            Return Result
        End SyncLock
    End Function

    Private Sub SetPending(Request As UpdateRequest)
        SyncLock PendingLock
            PendingRequest = Request
        End SyncLock
    End Sub

    Private Sub NavigateToUpdate(Instance As McInstance)
        RunInUi(
        Sub()
            If McInstanceLock.IsLocked(Instance) Then
                ClearPending()
                Hint("该版本正在被修改，请稍后再试！", HintType.Red)
                Return
            End If
            PageInstanceLeft.Instance = Instance
            FrmMain.PageChange(FormMain.PageType.InstanceSetup, FormMain.PageSubType.InstanceUpdate)
            If Not (FrmMain.PageCurrent = FormMain.PageType.InstanceSetup AndAlso FrmMain.PageCurrentSub = FormMain.PageSubType.InstanceUpdate) Then
                ClearPending()
                Return
            End If
            FrmInstanceUpdate?.ActivatePending()
        End Sub)
    End Sub

    ''' <summary>由页面在工作线程调用：解析包、建立差异计划。</summary>
    Public Function Analyze(Request As UpdateRequest, CancellationToken As CancellationToken, Progress As Action(Of Double)) As UpdateSession
        If Request Is Nothing OrElse Request.Instance Is Nothing Then Throw New ArgumentException("更新请求不完整")
        EnsureNativeCodecs()
        Dim Package As UpdatePackage = Nothing
        Try
            If Not String.IsNullOrEmpty(Request.LocalFile) Then
                Package = UpdatePackage.OpenLocal(Request.LocalFile, AddressOf ResolveCurseForgeFiles)
            Else
                Dim Version = Request.OnlineVersion
                If Version Is Nothing OrElse Version.DownloadUrls Is Nothing OrElse Version.DownloadUrls.Count = 0 Then
                    Throw New InvalidOperationException("在线版本没有可用的下载地址")
                End If
                HttpRangeSource.CurseForgeApiKey = CurseForgeAPIKey
                Dim ByteProgress As Action(Of Long, Long) =
                    Sub(Done, Total)
                        If Total > 0 AndAlso Progress IsNot Nothing Then Progress(Math.Min(0.35, Done / Total * 0.35))
                    End Sub
                Package = UpdatePackage.OpenRemote(Version.DownloadUrls, Version.Hash, Version.Size,
                    AddressOf ResolveCurseForgeFiles, ByteProgress, CancellationToken)
                Dim PlatformName = If(Request.OnlineProject Is Nothing, "", Request.OnlineProject.Platform.ToString)
                Package.SetSource(PlatformName, Request.OnlineProject?.Id, Version.Id,
                    Request.OnlineProject?.TranslatedName, Version.Display)
            End If
            CancellationToken.ThrowIfCancellationRequested()
            Dim Policies = UpdatePlanner.CreateDefaultPolicies(Package)
            Dim Plan = UpdatePlanner.Build(Package, Request.Instance.PathIndie, Request.Instance.Name, Policies,
                Sub(P) If Progress IsNot Nothing Then Progress(0.35 + 0.65 * P), CancellationToken)
            Return New UpdateSession(Request, Package, Policies, Plan)
        Catch
            Package?.Dispose()
            Throw
        End Try
    End Function

    ''' <summary>只重新计算差异计划（不重新打开更新包，不下载整包）。</summary>
    Public Function BuildPlan(Session As UpdateSession, Policies As UpdatePolicySet,
            CancellationToken As CancellationToken, Progress As Action(Of Double)) As UpdatePlan
        If Session Is Nothing OrElse Session.Package Is Nothing Then Throw New ArgumentException("更新会话无效")
        EnsureNativeCodecs()
        Return UpdatePlanner.Build(Session.Package, Session.Instance.PathIndie, Session.Instance.Name, Policies, Progress, CancellationToken)
    End Function

    ''' <summary>构造 PCL 的下载任务。只包含计划中真正需要下载的文件。</summary>
    Public Function BuildNetFiles(Session As UpdateSession) As List(Of NetFile)
        Dim Result As New List(Of NetFile)
        If Session Is Nothing OrElse Session.Plan Is Nothing Then Return Result
        Dim Plan = Session.Plan
        For Each Entry In Plan.Entries
            If Not Entry.NeedsSource OrElse Entry.Target Is Nothing Then Continue For
            If Entry.Target.Source <> PCLCS.IncrementalUpdate.UpdateSourceKind.Download Then Continue For
            Dim TargetPath = Path.Combine(Plan.StageDirectory, Entry.RelativePath.Replace("/"c, "\"c))
            Dim Urls = Entry.Target.DownloadUrls.ToList()
            If Urls.Count = 0 Then Continue For
            Dim MirrorUrls = Urls.Select(Function(Url) DlSourceModGet(Url)).Where(Function(Url) Not String.IsNullOrEmpty(Url)).ToList()
            Urls.AddRange(MirrorUrls)
            Urls = Urls.Distinct().ToList()
            Urls = ResourceVersion.ParseModrinthTrackArguments(Urls, ResourceVersion.DownloadReason.Update,
                Session.Package.Info.GameVersion, ModLoaders.None).ToList()
            Dim Checker As New FileChecker With {.ActualSize = If(Entry.ExpectedSize > 0, Entry.ExpectedSize, -1)}
            Select Case Entry.ExpectedAlgorithm
                Case "sha1", "sha256", "sha512", "md5"
                    If Not String.IsNullOrEmpty(Entry.ExpectedHash) Then Checker.Hash = Entry.ExpectedHash
            End Select
            Result.Add(New NetFile(Urls, TargetPath, Checker, True))
        Next
        Return Result
    End Function

    ''' <summary>下载前的暂存检查：删掉损坏的旧文件，保留可以安全复用的文件。</summary>
    Public Function PrepareDownloads(Session As UpdateSession) As List(Of NetFile)
        UpdateStager.PrepareDownloadStage(Session.Plan)
        Return BuildNetFiles(Session)
    End Function

    ''' <summary>检查实例的 Natives 是否被正在运行的游戏占用（与 PCL 的修改版本检查一致）。</summary>
    Public Sub CheckGameNotRunning(Instance As McInstance)
        For Each File In DirectoryUtils.EnumerateFiles(GetNativesFolder(Instance), includeSubDirectories:=True, searchPattern:="*.dll")
            If Not FileUtils.IsAvailable(File) Then Throw New Exception($"Natives 文件正在被占用，请关闭游戏后再次尝试：{File}")
        Next
    End Sub

    ''' <summary>下载并安装的 CurseForge 地图缓存解压到 saves；解压失败时删除缓存，下次计划会重新获取。</summary>
    Public Sub ExtractMapArchives(Session As UpdateSession, CancellationToken As CancellationToken, Progress As Action(Of Double))
        If Session Is Nothing OrElse Session.Plan Is Nothing Then Return
        Dim Entries = Session.Plan.Entries.Where(Function(Entry) Entry.NeedsSource AndAlso Entry.Target IsNot Nothing AndAlso Entry.Target.MapArchive AndAlso
                                                         (Entry.Change = PCLCS.IncrementalUpdate.UpdateChange.Add OrElse Entry.Change = PCLCS.IncrementalUpdate.UpdateChange.Modify)).ToList()
        If Entries.Count = 0 Then Return
        Dim SavesFolder = Path.Combine(Session.Instance.PathIndie, "saves")
        DirectoryUtils.Create(SavesFolder)
        For Index = 0 To Entries.Count - 1
            CancellationToken.ThrowIfCancellationRequested()
            Dim Entry = Entries(Index)
            Dim CachePath = Path.Combine(Session.Instance.PathIndie, Entry.RelativePath.Replace("/"c, "\"c))
            If Not FileUtils.Exists(CachePath) Then Throw New FileNotFoundException("地图缓存不存在，请重新计算更新计划", CachePath)
            Try
                MapArchives.ExtractToDirectory(CachePath, SavesFolder, CancellationToken)
            Catch ex As Exception
                Try
                    File.Delete(CachePath)
                Catch
                End Try
                Throw New Exception("地图解压失败，已清除缓存；请点击「重新计算」后再试：" & ex.Message, ex)
            End Try
            Progress?.Invoke((Index + 1) / Entries.Count)
        Next
    End Sub

    ''' <summary>释放 PCL 原生压缩库到缓存目录并配置 PCLCS。仅在首次需要时执行。</summary>
    Private Sub EnsureNativeCodecs()
        SyncLock NativeLock
            If NativeReady Then Return
            Dim Suffix = If(IntPtr.Size = 8, "64", "32")
            Dim Folder = PathTemp & "Cache\IncrementalUpdate\"
            DirectoryUtils.Create(Folder)
            Dim ZstdPath = Folder & "libzstd" & Suffix & ".dll"
            Dim ZlibPath = Folder & "zlib1_" & Suffix & ".dll"
            ExtractResources(ZstdPath, "libzstd" & Suffix)
            ExtractResources(ZlibPath, "zlib1_" & Suffix)
            NativeCodecs.Configure(ZstdPath, ZlibPath)
            NativeReady = True
        End SyncLock
    End Sub

    ''' <summary>CurseForge manifest 的 fileID → 下载信息。由 PCL 的 API 客户端批量解析，避免 PCLCS 内嵌 API Key。</summary>
    Public Function ResolveCurseForgeFiles(Files As IReadOnlyList(Of CurseForgeReference)) As IReadOnlyList(Of CurseForgeResolvedFile)
        Dim Result As New List(Of CurseForgeResolvedFile)
        If Files Is Nothing OrElse Files.Count = 0 Then Return Result
        Dim Missing As New List(Of CurseForgeReference)
        Dim SeenIds As New HashSet(Of Long)
        For Each Reference In Files
            If Reference.FileId <= 0 Then Continue For
            If CurseForgeCache.ContainsKey(Reference.FileId) Then Continue For
            If SeenIds.Add(Reference.FileId) Then Missing.Add(Reference)
        Next
        Dim Position = 0
        While Position < Missing.Count
            Dim Chunk = Missing.Skip(Position).Take(1000).ToList()
            Position += Chunk.Count
            Dim Ids = Chunk.Select(Function(R) R.FileId.ToString()).ToList()
            Dim Body = "{""fileIds"": [" & String.Join(",", Ids) & "]}"
            Dim DataToken = DlModRequest("https://api.curseforge.com/v1/mods/files", HttpMethod.Post, Body, "application/json")("data")
            Dim Data = TryCast(DataToken, JArray)
            If Data Is Nothing Then Throw New Exception("CurseForge 未返回文件信息")
            For Each Item In Data
                Dim ModJson = TryCast(Item, JObject)
                If ModJson Is Nothing OrElse ModJson("id") Is Nothing Then Continue For
                Dim FileId = Convert.ToInt64(ModJson("id").ToString())
                Dim Reference = Chunk.FirstOrDefault(Function(R) R.FileId = FileId)
                If Reference Is Nothing Then Continue For
                Dim Resolved = ResolveCurseForgeOne(ModJson, Reference)
                If Resolved IsNot Nothing Then CurseForgeCache(FileId) = Resolved
            Next
        End While
        For Each Reference In Files
            If Reference.FileId <= 0 Then Continue For
            Dim Cached As CurseForgeResolvedFile = Nothing
            If CurseForgeCache.TryGetValue(Reference.FileId, Cached) Then Result.Add(Cached)
        Next
        Return Result
    End Function

    Private Function ResolveCurseForgeOne(ModJson As JObject, Reference As CurseForgeReference) As CurseForgeResolvedFile
        Dim FileName = ModJson("fileName")?.ToString()
        If String.IsNullOrEmpty(FileName) Then Return Nothing
        Dim Folder As String = "mods"
        Dim Type As ResourceTypes = ResourceTypes.Mod
        Dim IsMapArchive As Boolean = False
        Dim Modules = TryCast(ModJson("modules"), JArray)
        If Modules IsNot Nothing AndAlso Modules.Count > 0 Then
            Dim ModuleNames = Modules.Select(Function(Item) Item("name")?.ToString()).Where(Function(Name) Name IsNot Nothing).ToList()
            If ModuleNames.Contains("META-INF") OrElse ModuleNames.Contains("mcmod.info") OrElse
               ModuleNames.Contains("fabric.mod.json") OrElse FileName.EndsWithF(".jar", True) Then
                Folder = "mods" : Type = ResourceTypes.Mod
            ElseIf ModuleNames.Contains("pack.mcmeta") Then
                Folder = "resourcepacks" : Type = ResourceTypes.ResourcePack
            ElseIf ModuleNames.Contains("shaders") Then
                Folder = "shaderpacks" : Type = ResourceTypes.Shader
            Else
                Folder = "saves" : Type = ResourceTypes.Map : IsMapArchive = True
            End If
        End If
        Dim Version = ResourceVersion.FromPlatformJson(ModJson, Type)
        If Not Version.DownloadAvailable OrElse String.IsNullOrEmpty(Version.FileName) OrElse Version.DownloadUrls Is Nothing OrElse Version.DownloadUrls.Count = 0 Then Return Nothing
        Dim TargetPath As String
        If IsMapArchive Then
            '地图压缩包保留在实例内的缓存目录，便于后续比较哈希；实际解压结果写到 saves。
            Dim CacheName = Path.GetFileName(Version.FileName)
            If String.IsNullOrEmpty(CacheName) Then Return Nothing
            TargetPath = ".pclmaps/" & CacheName & ".pclmap"
        Else
            TargetPath = Folder & "/" & Version.FileName
        End If
        Return New CurseForgeResolvedFile With {
            .ProjectId = Reference.ProjectId,
            .FileId = Reference.FileId,
            .TargetPath = TargetPath,
            .FileName = Version.FileName,
            .Sha1 = Version.Hash,
            .Size = Version.Size,
            .DownloadUrls = Version.DownloadUrls,
            .Required = Reference.Required,
            .MapArchive = IsMapArchive
        }
    End Function

End Module
