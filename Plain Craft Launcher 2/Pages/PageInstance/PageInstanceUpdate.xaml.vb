Imports System.Windows.Automation
Imports System.Windows.Input
Imports System.Windows.Threading
Imports PCLCS.IncrementalUpdate

Public Class PageInstanceUpdate
    Implements IRefreshable

    Private ReadOnly _pendingDisposals As New List(Of UpdateSession)
    Private ReadOnly _pendingThreads As New List(Of Thread)
    Private AnalyzeLoader As LoaderTask(Of UpdateRequest, UpdateSession)
    Private BuildLoader As LoaderTask(Of PlanBuildInput, UpdatePlan)
    Private _session As UpdateSession
    Private _request As UpdateRequest
    Private _successMessage As String
    Private _successPath As String
    Private _updatingPolicyUi As Boolean
    Private _rebuildRequested As Boolean
    Private _policyVersion As Long
    Private _planPolicyVersion As Long
    Private _policyEditing As Boolean
    Private _pendingApplyClick As Boolean
    Private _loadersReady As Boolean
    Private _runLog As UpdateRunLog
    Private _updateLogFilePath As String
    Private _uiLogLines As New List(Of String)
    Private _pendingLogLines As New List(Of String)
    Private _logFlushPending As Boolean
    Private _applyLoader As LoaderBase
    Private _applyProgressTimer As DispatcherTimer
    Private _applyStartedAt As DateTime
    Private _applyLastPercent As Integer
    Private _applyLastPhase As String
    Private _cancelRequested As Boolean

    Private Class PlanBuildInput
        Public Session As UpdateSession
        Public Policies As UpdatePolicySet
        Public Version As Long
    End Class

    Private Sub PageInstanceUpdate_Initialized(sender As Object, e As EventArgs) Handles Me.Initialized
        BuildLoader = New LoaderTask(Of PlanBuildInput, UpdatePlan)("重新计算更新计划", AddressOf BuildWorker)
        AddHandler BuildLoader.OnStateChangedUi, AddressOf BuildStateChanged
        LoadRebuilding.State = BuildLoader
        AddHandler CheckInitialDelete.Change, AddressOf InitialDeleteChanged
        AddHandler CheckMapExtract.Change, AddressOf MapExtractChanged
        _loadersReady = True
        AddHandler Me.PageEnter, AddressOf PageEntered
        AddHandler Me.PageExit, AddressOf PageExited
    End Sub

    Private Sub PageExited()
        If _applyProgressTimer IsNot Nothing Then _applyProgressTimer.Stop()
    End Sub

    Private Sub BeginRunLog(Request As UpdateRequest)
        EndRunLog()
        FlushPendingRunLogLines()
        _uiLogLines.Clear()
        TextUpdateLog.Text = ""
        _runLog = New UpdateRunLog()
        _updateLogFilePath = _runLog.FilePath
        AddHandler _runLog.LineWritten, AddressOf RunLogLineWritten
        CardUpdateLog.Visibility = Visibility.Visible
        If _runLog.FileAvailable Then
            LabUpdateLogPath.Text = "日志文件：" & _updateLogFilePath
            BtnOpenUpdateLog.IsEnabled = True
        Else
            LabUpdateLogPath.Text = "日志文件不可用：" & If(_runLog.FileError, "未知错误")
            BtnOpenUpdateLog.IsEnabled = False
        End If
        BtnCopyUpdateLog.IsEnabled = True
        _runLog.Write("====== 整合包更新日志 ======")
        _runLog.Write("实例：" & If(Request?.Instance?.Name, ""))
        _runLog.Write("NSCL 版本：" & VersionDisplay & " (" & VersionCode & ")")
        If Request IsNot Nothing Then
            _runLog.Write("目标实例：" & If(Request.Instance?.Name, ""))
            Try
                _runLog.Write("实例目录：" & If(Request.Instance?.PathIndie, ""))
            Catch
            End Try
            If Request.IsOnline Then
                _runLog.Write("更新源：在线整合包")
                _runLog.Write("项目：" & If(Request.OnlineProject?.TranslatedName, "") & "，版本：" & If(Request.OnlineVersion?.Display, ""))
            Else
                _runLog.Write("更新源：本地更新包")
                _runLog.Write("文件：" & If(Request.LocalFile, ""))
                Try
                    Dim Info = New FileInfo(Request.LocalFile)
                    If Info.Exists Then _runLog.Write("本地包大小：" & StringUtils.FormatByteSize(Info.Length))
                Catch
                End Try
            End If
        End If
    End Sub

    Private Sub EndRunLog()
        If _runLog Is Nothing Then Return
        FlushPendingRunLogLines()
        RemoveHandler _runLog.LineWritten, AddressOf RunLogLineWritten
        _runLog.Dispose()
        _runLog = Nothing
    End Sub

    Private Sub WriteRunLog(Message As String, Optional Level As LogLevel = LogLevel.Info, Optional Ex As Exception = Nothing)
        _runLog?.Write(Message, Level, Ex)
    End Sub

    Private Sub RunLogLineWritten(Line As String)
        RunInUi(Sub()
                    _pendingLogLines.Add(Line)
                    If _logFlushPending Then Return
                    _logFlushPending = True
                    Dispatcher.BeginInvoke(New Action(Sub() FlushPendingRunLogLines()))
                End Sub)
    End Sub

    Private Sub FlushPendingRunLogLines()
        _logFlushPending = False
        If _pendingLogLines.Count = 0 Then Return
        Dim NewLines = _pendingLogLines.ToArray()
        _pendingLogLines.Clear()
        _uiLogLines.AddRange(NewLines)
        Dim Rebuilt = False
        If _uiLogLines.Count > 1500 Then
            _uiLogLines.RemoveRange(0, _uiLogLines.Count - 1000)
            Rebuilt = True
        End If
        If Rebuilt Then
            TextUpdateLog.Text = String.Join(vbCrLf, _uiLogLines) & vbCrLf
        Else
            TextUpdateLog.AppendText(String.Join(vbCrLf, NewLines) & vbCrLf)
        End If
        TextUpdateLog.ScrollToEnd()
    End Sub

    Private Sub EnsureApplyProgressTimer()
        If _applyProgressTimer IsNot Nothing Then Return
        _applyProgressTimer = New DispatcherTimer With {.Interval = TimeSpan.FromMilliseconds(500)}
        AddHandler _applyProgressTimer.Tick, AddressOf ApplyProgressTick
    End Sub

    Private Sub ApplyProgressTick(sender As Object, e As EventArgs)
        If _applyLoader Is Nothing Then
            If _applyProgressTimer IsNot Nothing Then _applyProgressTimer.Stop()
            Return
        End If
        If _applyLoader.State = LoadState.Finished OrElse _applyLoader.State = LoadState.Failed OrElse _applyLoader.State = LoadState.Canceled Then
            If _applyProgressTimer IsNot Nothing Then _applyProgressTimer.Stop()
            Return
        End If
        Dim Progress = Math.Max(0, Math.Min(1, _applyLoader.Progress))
        Dim CurrentPhase = "准备中"
        Dim Combo = TryCast(_applyLoader, LoaderCombo(Of String))
        If Combo IsNot Nothing Then
            Dim Stage = Combo.Loaders.FirstOrDefault(Function(Item) Item.State = LoadState.Loading)
            If Stage IsNot Nothing Then CurrentPhase = Stage.Name
        End If
        Dim Percent = CInt(Math.Round(Progress * 100))
        BarApplying.Value = Percent
        If _cancelRequested Then
            LabApplyingStatus.Text = $"正在取消并等待回滚完成… · {Percent}%"
            Return
        End If
        LabApplyingStatus.Text = $"{CurrentPhase} · {Percent}% · 已用时 {(Date.Now - _applyStartedAt).ToString("mm\:ss")}"
        If CurrentPhase <> _applyLastPhase Then
            _applyLastPhase = CurrentPhase
            _applyLastPercent = Percent
            _runLog?.Write("当前阶段：" & CurrentPhase)
        ElseIf Percent >= _applyLastPercent + 10 Then
            _applyLastPercent = Percent
            _runLog?.Write("进度：" & Percent & "%")
        End If
    End Sub

    Private Sub AttachStageLog(Loader As LoaderBase)
        AddHandler Loader.OnStateChangedUi,
        Sub(Current As LoaderBase, NewState As LoadState, OldState As LoadState)
            Select Case NewState
                Case LoadState.Loading
                    WriteRunLog("阶段开始：" & Current.Name)
                Case LoadState.Finished
                    WriteRunLog($"阶段完成：{Current.Name}（{Math.Round(Current.Progress * 100)}%）")
                Case LoadState.Failed
                    WriteRunLog("阶段失败：" & Current.Name, LogLevel.Error, Current.Error)
                Case LoadState.Canceled
                    WriteRunLog("阶段取消：" & Current.Name, LogLevel.Warn)
            End Select
            If _runLog IsNot Nothing Then _runLog.Flush()
        End Sub
    End Sub

    Private Sub StartApplyProgress(Loader As LoaderBase)
        EnsureApplyProgressTimer()
        _applyLoader = Loader
        _applyStartedAt = Date.Now
        _applyLastPercent = -1
        _applyLastPhase = ""
        _cancelRequested = False
        BarApplying.Value = 0
        CardApplyStatus.Visibility = Visibility.Visible
        LoadApplying.State = Loader
        LabApplyingStatus.Text = "正在准备更新…"
        BtnCancelApplying.IsEnabled = True
        BtnSelectFile.IsEnabled = False
        BtnOnline.IsEnabled = False
        BtnClearSelection.IsEnabled = False
        PanPolicies.IsEnabled = False
        PanInitialDelete.IsEnabled = False
        PanMapExtract.IsEnabled = False
        BtnApply.IsEnabled = False
        BtnRefreshPlan.IsEnabled = False
        BtnCancel.IsEnabled = False
        _applyProgressTimer.Start()
        PanBack.ScrollToHome()
    End Sub

    Private Sub StopApplyProgress()
        If _applyProgressTimer IsNot Nothing Then _applyProgressTimer.Stop()
        _applyLoader = Nothing
        _cancelRequested = False
        CardApplyStatus.Visibility = Visibility.Collapsed
    End Sub

    Private Sub RestoreApplyControls()
        BtnRefreshPlan.IsEnabled = True
        BtnCancel.IsEnabled = True
        BtnCancelApplying.IsEnabled = True
        BtnSelectFile.IsEnabled = _session IsNot Nothing AndAlso Not _session.KeepAlive AndAlso PageInstanceLeft.Instance IsNot Nothing
        BtnOnline.IsEnabled = _session IsNot Nothing AndAlso Not _session.KeepAlive AndAlso PageInstanceLeft.Instance IsNot Nothing
        BtnClearSelection.IsEnabled = True
        PanPolicies.IsEnabled = True
        PanInitialDelete.IsEnabled = True
        PanMapExtract.IsEnabled = True
        BtnApply.IsEnabled = _session IsNot Nothing AndAlso _session.Plan IsNot Nothing AndAlso _session.Plan.CanApply AndAlso
                             (_session.Plan.AddCount + _session.Plan.ModifyCount + _session.Plan.DeleteCount) > 0 AndAlso
                             Not _session.KeepAlive
    End Sub

    Private Function IsOnPageInstance(Instance As McInstance) As Boolean
        Return Instance IsNot Nothing AndAlso PageInstanceLeft.Instance IsNot Nothing AndAlso
               PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, Instance.PathVersion)
    End Function

    ''' <summary>后台应用属于另一个版本时，不在当前版本的页面展示或恢复该任务的操作状态。</summary>
    Private Sub ShowForeignApplyNotice(Session As UpdateSession)
        If Session Is Nothing Then Return
        PanPlan.Visibility = Visibility.Collapsed
        CardLoading.Visibility = Visibility.Collapsed
        CardApplyStatus.Visibility = Visibility.Collapsed
        CardUpdateLog.Visibility = Visibility.Collapsed
        BtnClearSelection.Visibility = Visibility.Collapsed
        BtnSelectFile.IsEnabled = False
        BtnOnline.IsEnabled = False
        BtnClearSelection.IsEnabled = False
        BtnRefreshPlan.IsEnabled = False
        BtnApply.IsEnabled = False
        BtnCancel.IsEnabled = False
        PanPolicies.IsEnabled = False
        PanInitialDelete.IsEnabled = False
        PanMapExtract.IsEnabled = False
        LabInstance.Text = If(PageInstanceLeft.Instance Is Nothing, "尚未选择版本", "当前版本：" & PageInstanceLeft.Instance.Name)
        LabInstance.ToolTip = LabInstance.Text
        SetStatus($"{Session.Instance.Name} 的更新正在后台应用；完成前不能查看或开始其它更新。", MyHint.Themes.Blue, True)
    End Sub

    ''' <summary>回到正在应用更新的版本时，恢复进度、日志卡与取消状态。</summary>
    Private Sub RestoreKeepAliveUi()
        If _session Is Nothing OrElse Not _session.KeepAlive Then Return
        LabPlanStatus.Text = "更新正在后台应用，完成后会自动刷新当前版本。"
        BtnApply.IsEnabled = False
        If _runLog IsNot Nothing Then CardUpdateLog.Visibility = Visibility.Visible
        If _applyLoader IsNot Nothing Then
            CardApplyStatus.Visibility = Visibility.Visible
            LoadApplying.State = _applyLoader
            BtnCancelApplying.IsEnabled = _applyLoader.State = LoadState.Loading AndAlso Not _cancelRequested
            If _applyLoader.State = LoadState.Loading Then
                EnsureApplyProgressTimer()
                _applyProgressTimer.Start()
            End If
        End If
    End Sub

    Private Sub BtnCancelApplying_Click(sender As Object, e As EventArgs) Handles BtnCancelApplying.Click
        If _applyLoader Is Nothing OrElse _applyLoader.State <> LoadState.Loading Then Return
        If _cancelRequested Then Return
        _cancelRequested = True
        WriteRunLog("用户请求取消更新，正在等待当前文件操作与回滚安全结束…", LogLevel.Warn)
        LabApplyingStatus.Text = "正在取消并等待回滚完成…"
        BtnCancelApplying.IsEnabled = False
        _applyLoader.Cancel()
    End Sub

    Private Sub BtnCopyUpdateLog_Click(sender As Object, e As EventArgs) Handles BtnCopyUpdateLog.Click
        If String.IsNullOrEmpty(TextUpdateLog.Text) Then
            Hint("当前没有可复制的更新日志。", HintType.Blue)
            Return
        End If
        ClipboardSet(TextUpdateLog.Text)
    End Sub

    Private Sub BtnOpenUpdateLog_Click(sender As Object, e As EventArgs) Handles BtnOpenUpdateLog.Click
        If String.IsNullOrEmpty(_updateLogFilePath) OrElse Not File.Exists(_updateLogFilePath) Then
            Hint("当前没有可打开的更新日志文件。", HintType.Blue)
            Return
        End If
        If _runLog IsNot Nothing Then _runLog.Flush()
        OpenExplorer(_updateLogFilePath)
    End Sub

    Private Sub LogPlanToRun(Title As String, Plan As UpdatePlan)
        If _runLog Is Nothing OrElse Plan Is Nothing Then Return
        WriteRunLog($"{Title}：新增 {Plan.AddCount}，覆盖 {Plan.ModifyCount}，删除 {Plan.DeleteCount}，跳过 {Plan.SkipCount}，不变 {Plan.UnchangedCount}")
        WriteRunLog($"包内读取 {StringUtils.FormatByteSize(Plan.PackageReadBytes)}，目标下载 {StringUtils.FormatByteSize(Plan.DownloadBytes)}，计划写入 {StringUtils.FormatByteSize(Plan.WriteBytes)}")
        WriteRunLog("暂存目录：" & Plan.StageDirectory)
        If Plan.Package IsNot Nothing Then
            WriteRunLog($"更新包：{Plan.Package.DisplayName} {Plan.Package.Version}，来源 {(If(String.IsNullOrEmpty(Plan.Package.SourcePlatform), "本地", Plan.Package.SourcePlatform))}")
            WriteRunLog($"包信息：格式 {Plan.Package.FormatVersion}，游戏 {Plan.Package.GameVersion}，加载器 {Plan.Package.Loader}，标识 {Plan.Package.Identifier}，平台 {Plan.Package.SourcePlatform}，项目 {Plan.Package.SourceProjectId}，版本 {Plan.Package.SourceVersionId}")
            WriteRunLog($"包哈希：SHA256={If(Plan.Package.PackageSha256, "")}，SHA1={If(Plan.Package.PackageSha1, "")}，大小 {Plan.Package.PackageSize}")
            WriteRunLog($"期望整包哈希：{Plan.Package.ExpectedPackageHashAlgorithm} {If(Plan.Package.ExpectedPackageHash, "")}，已校验 {Plan.Package.PackageHashVerified}，Range 读取 {Plan.Package.UsedRangeReads}")
            Dim SignedText = If(Not Plan.Package.Signed.HasValue, "未知", If(Plan.Package.Signed.Value, "带有签名（应用前校验）", "未签名"))
            WriteRunLog("签名状态：" & SignedText & If(String.IsNullOrEmpty(Plan.Package.SignatureReason), "", "；" & Plan.Package.SignatureReason))
        End If
        For Each Warning In Plan.Warnings
            WriteRunLog("警告：" & Warning, LogLevel.Warn)
        Next
        For Each ErrorText In Plan.Errors
            WriteRunLog("错误：" & ErrorText, LogLevel.Error)
        Next
        Dim Listed As Integer = 0
        Dim ChangedTotal As Integer = Plan.Entries.Where(Function(Item) Item.Change <> UpdateChange.Unchanged).Count()
        For Each Entry In Plan.Entries
            If Entry.Change = UpdateChange.Unchanged Then Continue For
            If Listed >= 5000 Then Exit For
            Dim Detail = $"{Entry.Change} {Entry.RelativePath} | 策略 {UpdatePlanner.GetStrategyLabel(Entry.Strategy)} | 分组 {Entry.PolicyGroup} | 大小 {Entry.ExpectedSize}"
            If Entry.NeedsSource Then Detail &= " | 需要下载/读取"
            If Not String.IsNullOrEmpty(Entry.ExpectedHash) Then Detail &= $" | 预期 {Entry.ExpectedAlgorithm}:{Entry.ExpectedHash}"
            If Not String.IsNullOrEmpty(Entry.Reason) Then Detail &= " | " & Entry.Reason
            ' 文件级明细写入完整日志和 UI，但不逐行灌入 PCL 主日志。
            _runLog.Write(Detail, LogLevel.Info, Nothing, False)
            Listed += 1
        Next
        If ChangedTotal > Listed Then WriteRunLog($"其余 {ChangedTotal - Listed} 项变更未逐项列出；请查看计划诊断或完整日志。", LogLevel.Warn)
        If _runLog IsNot Nothing Then _runLog.Flush()
    End Sub

    Private Sub PageInstanceUpdate_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        If Not _loadersReady Then Return
        SyncCurrentInstance()
        ActivatePending()
        If _request Is Nothing AndAlso _session Is Nothing AndAlso CardLoading.Visibility <> Visibility.Visible Then ShowIdle()
    End Sub

    Private Sub PageEntered()
        If Not _loadersReady Then Return
        SyncCurrentInstance()
        ActivatePending()
        If _session IsNot Nothing AndAlso _session.KeepAlive AndAlso Not IsOnPageInstance(_session.Instance) Then
            ShowForeignApplyNotice(_session)
            Return
        End If
        Dim IsAnalyzing = _request IsNot Nothing AndAlso AnalyzeLoader IsNot Nothing AndAlso AnalyzeLoader.State = LoadState.Loading
        If _request IsNot Nothing AndAlso Not IsAnalyzing AndAlso _session IsNot Nothing Then
            ShowPlan(False)
            If _session.KeepAlive Then
                RestoreKeepAliveUi()
            Else
                ' 页面隐藏期间本地文件可能被其他任务修改；回来时按当前文件重新比较，并保留用户策略。
                StartPolicyRebuild()
            End If
        ElseIf _request Is Nothing AndAlso _session Is Nothing AndAlso Not IsAnalyzing Then
            ShowIdle()
        End If
        TryDisposePendingSessions()
    End Sub

    ''' <summary>取回模块里预置的请求并开始分析。</summary>
    Public Sub ActivatePending()
        If _session IsNot Nothing AndAlso _session.KeepAlive Then Return
        Dim Pending = ModPackUpdate.TakePending()
        If Pending Is Nothing Then Return
        If PageInstanceLeft.Instance Is Nothing OrElse
           Not PathUtils.IsSame(Pending.Instance.PathVersion, PageInstanceLeft.Instance.PathVersion) Then
            Hint("目标版本已切换，已取消这次更新包选择。", HintType.Red)
            Return
        End If
        StartAnalysis(Pending)
    End Sub

    Public Sub OnUpdateSuccess(NewInstance As McInstance, Report As ApplyReport, CompletedSession As UpdateSession)
        If CompletedSession IsNot Nothing Then CompletedSession.KeepAlive = False
        If _session IsNot Nothing AndAlso _session Is CompletedSession Then
            '由调用方在 OnUpdateSuccess 返回后统一 ReleaseApplyingSession，避免重复释放更新包。
            _session = Nothing
        End If
        _pendingApplyClick = False
        _policyEditing = False
        If _request IsNot Nothing AndAlso PathUtils.IsSame(_request.Instance.PathVersion, NewInstance.PathVersion) Then _request = Nothing
        Dim Message As String
        If Report Is Nothing Then
            Message = $"{NewInstance.Name} 的整合包更新已完成。"
        Else
            Message = $"{NewInstance.Name} 的整合包更新已完成：新增 {Report.Added}，覆盖 {Report.Modified}，删除 {Report.Deleted}，跳过 {Report.Skipped}。"
            If Report.MapExtracted > 0 Then Message &= $" 已解压地图文件 {Report.MapExtracted} 个。"
            If Report.MapSkipped > 0 Then Message &= $" 按存档策略跳过地图文件 {Report.MapSkipped} 个。"
            If Report.Warnings IsNot Nothing AndAlso Report.Warnings.Count > 0 Then Message &= " " & If(Report.Warnings(0), "")
        End If
        '共享的更新页可能正在为另一个版本分析或显示计划；不要把 A 的成功提示显示到 B 上。
        If PageInstanceLeft.Instance Is Nothing OrElse Not PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, NewInstance.PathVersion) OrElse
           _session IsNot Nothing OrElse _request IsNot Nothing Then
            Hint($"{NewInstance.Name} 的整合包更新完成！", HintType.Green)
            If IsVisible AndAlso _session Is Nothing AndAlso _request Is Nothing Then ShowIdle()
            Return
        End If
        _successMessage = Message
        _successPath = NewInstance.PathVersion
        If IsVisible Then ShowIdle()
        Hint("整合包更新完成！", HintType.Green)
    End Sub

    ''' <summary>应用任务结束后释放生命周期；若页面仍持有该会话（失败后重试），保留给页面。</summary>
    Public Sub ReleaseApplyingSession(Session As UpdateSession)
        If Session Is Nothing Then Return
        Session.KeepAlive = False
        If _session IsNot Session Then Session.Dispose()
    End Sub

    Private Sub SyncCurrentInstance()
        '更新正在后台写入时，不能用切换版本清空当前任务和日志；等任务结束后再同步。
        If _session IsNot Nothing AndAlso _session.KeepAlive Then Return
        If PageInstanceLeft.Instance Is Nothing Then
            If _session IsNot Nothing OrElse _request IsNot Nothing Then ClearSelection(False, False)
            Return
        End If
        If _session IsNot Nothing AndAlso Not PathUtils.IsSame(_session.Instance.PathVersion, PageInstanceLeft.Instance.PathVersion) Then
            ClearSelection(False, False)
        ElseIf _request IsNot Nothing AndAlso Not PathUtils.IsSame(_request.Instance.PathVersion, PageInstanceLeft.Instance.PathVersion) Then
            ClearSelection(False, False)
        End If
    End Sub

    Private Sub StartAnalysis(Request As UpdateRequest)
        If Request Is Nothing Then Return
        If _session IsNot Nothing AndAlso _session.KeepAlive Then Return
        If String.IsNullOrEmpty(_successPath) OrElse PathUtils.IsSame(_successPath, Request.Instance.PathVersion) Then
            _successMessage = ""
            _successPath = Nothing
        End If
        _rebuildRequested = False
        _pendingApplyClick = False
        _policyEditing = False
        _policyVersion = 0
        _planPolicyVersion = 0
        StopApplyProgress()
        EndRunLog()
        If _session IsNot Nothing Then
            DisposeSessionSafe(_session)
            _session = Nothing
        End If
        If BuildLoader IsNot Nothing AndAlso BuildLoader.State = LoadState.Loading Then BuildLoader.Cancel()
        _request = Request
        BeginRunLog(Request)
        WriteRunLog("开始分析更新包…")
        PanPlan.Visibility = Visibility.Collapsed
        CardLoading.Visibility = Visibility.Visible
        LoadAnalyzing.Text = If(Request.IsOnline, "正在读取在线更新包并比较差异", "正在读取更新包并比较差异")
        HintStatus.Visibility = Visibility.Collapsed
        BtnClearSelection.Visibility = Visibility.Visible
        If AnalyzeLoader IsNot Nothing AndAlso AnalyzeLoader.State = LoadState.Loading Then AnalyzeLoader.Cancel()
        AnalyzeLoader = New LoaderTask(Of UpdateRequest, UpdateSession)("分析更新包", AddressOf AnalyzeWorker)
        AddHandler AnalyzeLoader.OnStateChangedUi, AddressOf AnalyzeStateChanged
        LoadAnalyzing.State = AnalyzeLoader
        AnalyzeLoader.Start(Request, IsForceRestart:=True)
    End Sub

    Private Sub AnalyzeWorker(Task As LoaderTask(Of UpdateRequest, UpdateSession))
        Dim Request = Task.Input
        Dim Result As UpdateSession = Nothing
        Try
            Result = ModPackUpdate.Analyze(Request, Task.CreateCancellationToken(),
                Sub(P) Task.Progress = P)
            If Task.IsCanceled OrElse Task.Input IsNot Request Then
                Result?.Dispose()
                Return
            End If
            Task.Output = Result
        Catch
            Result?.Dispose()
            Throw
        End Try
    End Sub

    Private Sub AnalyzeStateChanged(Loader As LoaderBase, NewState As LoadState, OldState As LoadState)
        Dim Task = CType(Loader, LoaderTask(Of UpdateRequest, UpdateSession))
        If Loader IsNot AnalyzeLoader Then
            If NewState = LoadState.Finished Then Task.Output?.Dispose()
            Return
        End If
        Select Case NewState
            Case LoadState.Loading
                If Task.Input Is _request Then
                    PanPlan.Visibility = Visibility.Collapsed
                    CardLoading.Visibility = Visibility.Visible
                    HintStatus.Visibility = Visibility.Collapsed
                End If
            Case LoadState.Finished
                If Task.Input IsNot _request Then
                    Task.Output?.Dispose()
                    Return
                End If
                CardLoading.Visibility = Visibility.Collapsed
                If Task.Output Is Nothing Then
                    WriteRunLog("分析更新包没有返回结果。", LogLevel.Error)
                    ShowError("分析更新包没有返回结果。")
                    Return
                End If
                _session = Task.Output
                _request = _session.Request
                _policyVersion = 0
                _planPolicyVersion = 0
                _policyEditing = False
                _pendingApplyClick = False
                LogPlanToRun("分析完成", _session.Plan)
                ShowPlan(True)
            Case LoadState.Failed
                If Task.Input IsNot _request Then Return
                CardLoading.Visibility = Visibility.Collapsed
                PanPlan.Visibility = Visibility.Collapsed
                WriteRunLog("分析更新包失败。", LogLevel.Error, Task.Error)
                ShowError("分析更新包失败：" & If(Task.Error Is Nothing, "未知错误", Task.Error.GetDisplay(True)))
            Case LoadState.Canceled
                If Task.Input IsNot _request Then Return
                CardLoading.Visibility = Visibility.Collapsed
                WriteRunLog("分析更新包已取消。", LogLevel.Warn)
                If _session Is Nothing Then ShowIdle()
        End Select
        TryDisposePendingSessions()
    End Sub

    Private Sub BuildWorker(Task As LoaderTask(Of PlanBuildInput, UpdatePlan))
        Dim Input = Task.Input
        If Input Is Nothing OrElse Input.Session Is Nothing Then Return
        Dim NewPlan = ModPackUpdate.BuildPlan(Input.Session, Input.Policies, Task.CreateCancellationToken(),
            Sub(P) Task.Progress = P)
        If Task.IsCanceled OrElse Task.Input IsNot Input Then Return
        Task.Output = NewPlan
    End Sub

    Private Sub BuildStateChanged(Loader As LoaderBase, NewState As LoadState, OldState As LoadState)
        Dim Task = CType(Loader, LoaderTask(Of PlanBuildInput, UpdatePlan))
        Dim Input = Task.Input
        Dim IsCurrent = Input IsNot Nothing AndAlso Input.Session Is _session AndAlso _session IsNot Nothing
        Dim AppliedOutput As Boolean = False
        LoadRebuilding.Visibility = If(NewState = LoadState.Loading, Visibility.Visible, Visibility.Collapsed)
        Select Case NewState
            Case LoadState.Loading
                If IsCurrent Then
                    LabPlanStatus.Text = "正在按当前策略重新计算…"
                End If
            Case LoadState.Finished
                If IsCurrent AndAlso Task.Output IsNot Nothing AndAlso Input.Version = _policyVersion AndAlso
                   Not _rebuildRequested AndAlso Not _policyEditing Then
                    Dim OldPlan = _session.Plan
                    _session.Plan = Task.Output
                    _session.Policies = Task.Output.Policies
                    _planPolicyVersion = Input.Version
                    AppliedOutput = True
                    LogPlanToRun("策略重算完成", Task.Output)
                    If OldPlan IsNot Nothing AndAlso Not PathUtils.IsSame(OldPlan.StageDirectory, Task.Output.StageDirectory) Then UpdateStager.ClearStage(OldPlan)
                    ShowPlan(False)
                    If Task.Output.CanApply AndAlso (Task.Output.AddCount + Task.Output.ModifyCount + Task.Output.DeleteCount) > 0 Then
                        LabPlanStatus.Text = "已按当前策略重新计算完成。"
                    End If
                ElseIf IsCurrent Then
                    WriteRunLog($"丢弃版本不匹配或已过期的策略计算结果（结果版本 {If(Input Is Nothing, "未知", Input.Version.ToString())}，当前版本 {_policyVersion}）。", LogLevel.Warn)
                    _rebuildRequested = True
                End If
            Case LoadState.Failed
                If IsCurrent Then
                    WriteRunLog("策略重新计算失败。", LogLevel.Error, Task.Error)
                    LabPlanStatus.Text = "策略重新计算失败：" & If(Task.Error Is Nothing, "未知错误", Task.Error.GetDisplay(True))
                    BtnApply.IsEnabled = False
                    _pendingApplyClick = False
                End If
            Case LoadState.Canceled
        End Select
        If AppliedOutput AndAlso _pendingApplyClick AndAlso Not _policyEditing Then
            Dispatcher.BeginInvoke(New Action(AddressOf ContinuePendingApply))
        ElseIf _rebuildRequested AndAlso _session IsNot Nothing AndAlso NewState <> LoadState.Loading AndAlso Not _policyEditing Then
            _rebuildRequested = False
            StartPolicyRebuild()
        End If
        TryDisposePendingSessions()
    End Sub

    Private Sub ContinuePendingApply()
        If Not _pendingApplyClick Then Return
        If _session Is Nothing OrElse BuildLoader.State = LoadState.Loading OrElse _policyEditing OrElse
           _policyVersion <> _planPolicyVersion Then Return
        _pendingApplyClick = False
        BtnApply_Click(Nothing, Nothing)
    End Sub

    Private Sub TryDisposePendingSessions()
        If _pendingDisposals.Count = 0 Then Return
        If BuildLoader IsNot Nothing AndAlso BuildLoader.State = LoadState.Loading Then Return
        If _pendingThreads.Any(Function(T) T IsNot Nothing AndAlso T.IsAlive) Then Return
        For Each Session In _pendingDisposals
            Session.Dispose()
        Next
        _pendingDisposals.Clear()
        _pendingThreads.Clear()
    End Sub

    Private Sub DisposeSessionSafe(Session As UpdateSession)
        If Session Is Nothing Then Return
        If Session.KeepAlive Then Return
        If BuildLoader IsNot Nothing AndAlso BuildLoader.State = LoadState.Loading Then
            _pendingDisposals.Add(Session)
            Dim OldThread = BuildLoader.LastRunningThread
            BuildLoader.Cancel()
            If OldThread IsNot Nothing Then _pendingThreads.Add(OldThread)
            If OldThread IsNot Nothing AndAlso OldThread.IsAlive Then
                RunInNewThread(Sub()
                    Try
                        OldThread.Join()
                    Catch
                    End Try
                    RunInUi(Sub() TryDisposePendingSessions())
                End Sub, "等待更新计划任务结束")
            Else
                TryDisposePendingSessions()
            End If
        Else
            Session.Dispose()
        End If
    End Sub

    Private Sub ClearSelection(Optional ShowHint As Boolean = True, Optional ClearPendingRequest As Boolean = True)
        If _session IsNot Nothing AndAlso _session.KeepAlive Then
            Hint("更新正在后台应用，完成后会自动刷新当前版本。", HintType.Blue)
            Return
        End If
        If ClearPendingRequest Then ModPackUpdate.ClearPending()
        _request = Nothing
        If String.IsNullOrEmpty(_successPath) OrElse PageInstanceLeft.Instance Is Nothing OrElse
           PathUtils.IsSame(_successPath, PageInstanceLeft.Instance.PathVersion) Then
            _successMessage = ""
            _successPath = Nothing
        End If
        _rebuildRequested = False
        _pendingApplyClick = False
        _policyEditing = False
        _policyVersion = 0
        _planPolicyVersion = 0
        If AnalyzeLoader IsNot Nothing AndAlso AnalyzeLoader.State = LoadState.Loading Then AnalyzeLoader.Cancel()
        If _session IsNot Nothing Then
            DisposeSessionSafe(_session)
            _session = Nothing
        End If
        PanPlan.Visibility = Visibility.Collapsed
        CardLoading.Visibility = Visibility.Collapsed
        ShowIdle()
        If ShowHint Then Hint("已清除更新包选择。", HintType.Blue)
    End Sub

    Public Sub Refresh() Implements IRefreshable.Refresh
        SyncCurrentInstance()
        If _session IsNot Nothing AndAlso _session.KeepAlive AndAlso Not IsOnPageInstance(_session.Instance) Then
            ShowForeignApplyNotice(_session)
            Return
        End If
        If _request IsNot Nothing AndAlso _session Is Nothing Then
            StartAnalysis(_request)
        ElseIf _session IsNot Nothing Then
            If _session.KeepAlive Then
                ShowPlan(False)
                RestoreKeepAliveUi()
            Else
                ' 刷新重新比较当前文件，但保留用户调整过的策略；只有“重新分析更新包”才回到默认策略。
                StartPolicyRebuild()
            End If
        Else
            ShowIdle()
        End If
    End Sub

    '================ 界面 ================

    Private Sub ShowIdle()
        StopApplyProgress()
        EndRunLog()
        PanPlan.Visibility = Visibility.Collapsed
        CardLoading.Visibility = Visibility.Collapsed
        CardUpdateLog.Visibility = Visibility.Collapsed
        BtnClearSelection.Visibility = Visibility.Collapsed
        BtnClearSelection.IsEnabled = True
        BtnSelectFile.IsEnabled = PageInstanceLeft.Instance IsNot Nothing
        BtnOnline.IsEnabled = PageInstanceLeft.Instance IsNot Nothing
        LabInstance.Text = If(PageInstanceLeft.Instance Is Nothing, "尚未选择版本", "当前版本：" & PageInstanceLeft.Instance.Name)
        LabInstance.ToolTip = LabInstance.Text
        If Not String.IsNullOrEmpty(_successMessage) AndAlso Not String.IsNullOrEmpty(_successPath) AndAlso
           PageInstanceLeft.Instance IsNot Nothing AndAlso PathUtils.IsSame(_successPath, PageInstanceLeft.Instance.PathVersion) Then
            SetStatus(_successMessage, MyHint.Themes.Blue, True)
        Else
            HintStatus.Visibility = Visibility.Collapsed
        End If
    End Sub

    Private Sub ShowError(Message As String)
        PanPlan.Visibility = Visibility.Collapsed
        CardLoading.Visibility = Visibility.Collapsed
        CardApplyStatus.Visibility = Visibility.Collapsed
        BtnClearSelection.Visibility = Visibility.Visible
        SetStatus(Message, MyHint.Themes.Red, True)
    End Sub

    Private Sub SetStatus(Message As String, Theme As MyHint.Themes, Visible As Boolean)
        HintStatus.Text = Message
        HintStatus.Theme = Theme
        HintStatus.Visibility = If(Visible, Visibility.Visible, Visibility.Collapsed)
    End Sub

    Private Sub ShowPlan(ScrollToTop As Boolean)
        If _session Is Nothing OrElse _session.Plan Is Nothing Then Return
        Dim Session = _session
        Dim Plan = Session.Plan
        Dim Instance = Session.Instance
        Dim Info = Session.Package.Info

        CardLoading.Visibility = Visibility.Collapsed
        PanPlan.Visibility = Visibility.Visible
        HintStatus.Visibility = Visibility.Collapsed
        BtnClearSelection.Visibility = Visibility.Visible
        BtnSelectFile.IsEnabled = Not Session.KeepAlive AndAlso PageInstanceLeft.Instance IsNot Nothing
        BtnOnline.IsEnabled = Not Session.KeepAlive AndAlso PageInstanceLeft.Instance IsNot Nothing
        LabInstance.Text = If(PageInstanceLeft.Instance Is Nothing, "当前版本：" & Instance.Name, "当前版本：" & PageInstanceLeft.Instance.Name)
        LabInstance.ToolTip = LabInstance.Text

        LabPackageTitle.Text = (If(String.IsNullOrEmpty(Info.DisplayName), "整合包更新", Info.DisplayName) & " " & If(String.IsNullOrEmpty(Info.Version), "", Info.Version)).Trim()
        Dim SourceName = If(String.IsNullOrEmpty(Info.SourcePlatform), "本地更新包", Info.SourcePlatform)
        Dim FormatText = If(Session.Package.Format = UpdatePackageFormat.Eapk2, "EAPK2", "ZIP")
        LabPackageMeta.Text = $"来源：{SourceName}    格式：{FormatText}    {Info.SourceFileName}"
        If Info.Signed.HasValue AndAlso Info.Signed.Value Then
            HintSignature.Theme = MyHint.Themes.Blue
            HintSignature.Text = "完整性：更新包带有签名；应用前会校验全部内容，校验失败不会写入实例。"
        Else
            HintSignature.Theme = MyHint.Themes.Yellow
            HintSignature.Text = "完整性：更新包未签名，只能校验文件哈希与压缩包 CRC，无法验证发布者身份。"
        End If
        HintSignature.Visibility = Visibility.Visible
        HintRemoteIntegrity.Visibility = If(Info.UsedRangeReads, Visibility.Visible, Visibility.Collapsed)

        Dim CurrentVersion = If(Instance.Version Is Nothing, "", Instance.Version.VanillaName)
        Dim GameMismatch = Not String.IsNullOrEmpty(Info.GameVersion) AndAlso Not String.IsNullOrEmpty(CurrentVersion) AndAlso
                           Not String.Equals(Info.GameVersion, "Unknown", StringComparison.OrdinalIgnoreCase) AndAlso
                           Not String.Equals(Info.GameVersion, CurrentVersion, StringComparison.OrdinalIgnoreCase)
        Dim LoaderWarningText = LoaderMismatchText(Plan, Instance)
        If GameMismatch OrElse Not String.IsNullOrEmpty(LoaderWarningText) Then
            Dim Parts As New List(Of String)
            If GameMismatch Then Parts.Add($"更新包面向 Minecraft {Info.GameVersion}")
            If Not String.IsNullOrEmpty(LoaderWarningText) Then Parts.Add(LoaderWarningText)
            HintVersion.Text = String.Join("；", Parts) & "。本功能只更新文件，不会切换游戏本体或加载器。"
            HintVersion.Visibility = Visibility.Visible
        Else
            HintVersion.Visibility = Visibility.Collapsed
        End If
        If Not PathUtils.IsSame(Instance.PathIndie, Instance.PathVersion) Then
            HintIsolation.Text = "当前版本未开启版本隔离，更新会修改共享的 Mod、配置与存档目录，可能影响其他版本。建议先在版本设置中开启版本隔离。"
            HintIsolation.Visibility = Visibility.Visible
        Else
            HintIsolation.Visibility = Visibility.Collapsed
        End If

        LabSummary.Text = $"新增 {Plan.AddCount} · 覆盖 {Plan.ModifyCount} · 删除 {Plan.DeleteCount} · 不变 {Plan.UnchangedCount} · 跳过 {Plan.SkipCount}"
        LabSize.Text = $"变更目标下载 {StringUtils.FormatByteSize(Plan.DownloadBytes)} · 变更目标包内读取 {StringUtils.FormatByteSize(Plan.PackageReadBytes)}"
        LabPackageBytes.Text = $"变更目标写入 {StringUtils.FormatByteSize(Plan.WriteBytes)} · 变更目标删除 {StringUtils.FormatByteSize(Plan.DeleteBytes)}（验签与地图解压的额外读写另计）"
        If Plan.Errors.Count > 0 Then
            HintErrors.Text = "无法应用：" & String.Join("；", Plan.Errors.Take(3))
            HintErrors.Visibility = Visibility.Visible
        Else
            HintErrors.Visibility = Visibility.Collapsed
        End If

        PanPlanWarnings.Children.Clear()
        Dim ShownWarnings = 0
        For Each Warning In Plan.Warnings
            If ShownWarnings >= 6 Then Exit For
            PanPlanWarnings.Children.Add(New MyHint With {
                .Text = Warning,
                .Theme = MyHint.Themes.Yellow,
                .HasBorder = True,
                .Margin = New Thickness(0, 4, 0, 0)
            })
            ShownWarnings += 1
        Next
        If Plan.Warnings.Count > ShownWarnings Then
            PanPlanWarnings.Children.Add(New MyHint With {
                .Text = $"另有 {Plan.Warnings.Count - ShownWarnings} 条提示未在页面展开。",
                .Theme = MyHint.Themes.Yellow,
                .HasBorder = True,
                .Margin = New Thickness(0, 4, 0, 0)
            })
        End If

        If String.IsNullOrEmpty(Info.Changelog) Then
            CardChangelog.Visibility = Visibility.Collapsed
        Else
            CardChangelog.Visibility = Visibility.Visible
            TextChangelog.Text = Info.Changelog
        End If

        Dim DetailLines As New List(Of String)
        Dim ChangedMapArchives = Plan.Entries.Where(Function(E) E.NeedsSource AndAlso E.Target IsNot Nothing AndAlso E.Target.MapArchive).ToList()
        Dim DetailEntries = Plan.Entries.Where(Function(E) E.Change <> PCLCS.IncrementalUpdate.UpdateChange.Unchanged).
                                OrderBy(Function(E) DetailPriority(E.Change)).ThenBy(Function(E) E.RelativePath).ToList()
        Dim DetailShown = 0
        For Each Entry In DetailEntries
            If DetailShown >= 1200 Then Continue For
            Dim Label As String
            Select Case Entry.Change
                Case PCLCS.IncrementalUpdate.UpdateChange.Add : Label = "新增"
                Case PCLCS.IncrementalUpdate.UpdateChange.Modify : Label = "覆盖"
                Case PCLCS.IncrementalUpdate.UpdateChange.Delete : Label = "删除"
                Case PCLCS.IncrementalUpdate.UpdateChange.Skip : Label = "跳过"
                Case Else : Label = Entry.Change.ToString()
            End Select
            Dim StrategyText = " [" & UpdatePlanner.GetStrategyLabel(Entry.Strategy) & "]"
            Dim ReasonText = If(String.IsNullOrEmpty(Entry.Reason), "", "  " & Entry.Reason)
            DetailLines.Add($"{Label}  {Entry.RelativePath}{StrategyText}{ReasonText}")
            DetailShown += 1
        Next
        If ChangedMapArchives.Count > 0 Then
            Dim MapSavesGroup As PolicyGroup = Nothing
            Dim MapSavesEnabled = Session.Policies.Groups.TryGetValue("saves", MapSavesGroup) AndAlso MapSavesGroup.Enabled
            For Each MapEntry In ChangedMapArchives
                Dim MapMode As String
                If Not Session.Policies.MapExtract Then
                    MapMode = "已关闭解压，仅保留缓存"
                ElseIf Not MapSavesEnabled Then
                    MapMode = "存档策略未启用，仅保留缓存"
                ElseIf MapSavesGroup.Strategy = UpdateStrategy.SkipSame Then
                    MapMode = "下载后按存档策略仅新增缺失地图文件"
                Else
                    MapMode = "下载后按存档策略更新地图文件"
                End If
                DetailLines.Add($"地图解压  {MapEntry.RelativePath} → saves/  [{MapMode}]")
            Next
        End If
        If DetailLines.Count = 0 Then DetailLines.Add("没有需要变更的文件。")
        If DetailEntries.Count > DetailShown Then DetailLines.Add($"……仍有 {DetailEntries.Count - DetailShown} 项未列出（删除、覆盖项已优先展示）；请调整策略或缩小更新范围。")
        TextDetails.Text = String.Join(vbCrLf, DetailLines)
        CardDetails.Visibility = Visibility.Visible

        BuildPolicyRows(Session.Policies)
        _updatingPolicyUi = True
        PanInitialDelete.Visibility = If(Plan.HasPreviousManifest, Visibility.Collapsed, Visibility.Visible)
        CheckInitialDelete.Checked = Session.Policies.AllowInitialDelete
        PanMapExtract.Visibility = If(ChangedMapArchives.Count > 0, Visibility.Visible, Visibility.Collapsed)
        CheckMapExtract.Checked = Session.Policies.MapExtract
        _updatingPolicyUi = False
        If Session.Policies.PathStrategies.Count > 0 Then
            HintPathStrategies.Text = $"另有 {Session.Policies.PathStrategies.Count} 条逐文件/子目录策略（例如 options.txt 保留键位）优先于目录策略应用，不在此逐条显示。"
            HintPathStrategies.Visibility = Visibility.Visible
        Else
            HintPathStrategies.Visibility = Visibility.Collapsed
        End If

        Dim Rebuilding = BuildLoader.State = LoadState.Loading OrElse _policyVersion <> _planPolicyVersion OrElse
                         _rebuildRequested OrElse _policyEditing
        BtnApply.IsEnabled = Not Session.KeepAlive AndAlso BuildLoader.State <> LoadState.Failed AndAlso
                             ((Plan.CanApply AndAlso (Plan.AddCount + Plan.ModifyCount + Plan.DeleteCount) > 0) OrElse Rebuilding)
        BtnRefreshPlan.IsEnabled = Not Session.KeepAlive
        BtnCancel.IsEnabled = Not Session.KeepAlive
        BtnClearSelection.IsEnabled = Not Session.KeepAlive
        PanPolicies.IsEnabled = Not Session.KeepAlive
        PanInitialDelete.IsEnabled = Not Session.KeepAlive
        PanMapExtract.IsEnabled = Not Session.KeepAlive
        If Session.KeepAlive Then
            LabPlanStatus.Text = "更新正在后台应用，完成后会自动刷新当前版本。"
        ElseIf Rebuilding Then
            LabPlanStatus.Text = "正在按最新策略重新计算，完成后会应用最新计划。"
        ElseIf Plan.CanApply AndAlso (Plan.AddCount + Plan.ModifyCount + Plan.DeleteCount) = 0 Then
            LabPlanStatus.Text = "当前已是最新内容，没有需要写入的文件。"
        ElseIf Plan.Errors.Count > 0 Then
            LabPlanStatus.Text = $"存在 {Plan.Errors.Count} 项错误，不能应用。"
        Else
            LabPlanStatus.Text = "策略修改后会自动重新计算；应用前还会再校验一次。"
        End If
        If ScrollToTop Then PanBack.ScrollToHome()
    End Sub

    Private Sub BuildPolicyRows(Policies As UpdatePolicySet)
        Dim FocusKey As String = Nothing
        Dim FocusKind As String = Nothing
        Dim Focused = TryCast(Keyboard.FocusedElement, FrameworkElement)
        If Focused IsNot Nothing AndAlso PanPolicies.IsAncestorOf(Focused) AndAlso Focused.Tag IsNot Nothing Then
            If TypeOf Focused Is MyCheckBox Then
                FocusKind = "check"
            ElseIf TypeOf Focused Is MyComboBox Then
                FocusKind = "combo"
            End If
            If FocusKind IsNot Nothing Then FocusKey = Focused.Tag.ToString()
        End If
        _updatingPolicyUi = True
        PanPolicies.Children.Clear()
        For Each Group In Policies.Groups.Values.OrderBy(Function(G) GroupSortOrder(G.Key)).ThenBy(Function(G) G.Key).ToList()
            Dim CurrentCheck As New MyCheckBox With {
                .Text = GroupTitle(Group.Key),
                .Checked = Group.Enabled,
                .VerticalAlignment = VerticalAlignment.Center,
                .Margin = New Thickness(0, 0, 8, 0),
                .ToolTip = GroupTitle(Group.Key),
                .Tag = Group.Key
            }
            CurrentCheck.LabText.TextWrapping = TextWrapping.Wrap
            Dim CurrentCombo As New MyComboBox With {
                .Width = 170,
                .Height = 28,
                .HorizontalAlignment = HorizontalAlignment.Right,
                .VerticalAlignment = VerticalAlignment.Center,
                .ToolTip = GroupTitle(Group.Key) & " 更新策略",
                .Tag = Group.Key
            }
            AutomationProperties.SetName(CurrentCombo, GroupTitle(Group.Key) & " 更新策略")
            Dim Strategies = UpdatePlanner.GetStrategyList(Group.Key).ToList()
            If Not Strategies.Contains(Group.Strategy) Then Strategies.Add(Group.Strategy)
            Dim SelectedIndex = 0
            For Index = 0 To Strategies.Count - 1
                Dim Strategy = Strategies(Index)
                CurrentCombo.Items.Add(New MyComboBoxItem With {
                    .Content = UpdatePlanner.GetStrategyLabel(Strategy),
                    .Tag = Strategy.ToString()
                })
                If Strategy = Group.Strategy Then SelectedIndex = Index
            Next
            CurrentCombo.SelectedIndex = SelectedIndex
            Dim Row As New Grid With {.MinHeight = 32, .Margin = New Thickness(0, 1, 0, 1)}
            Row.ColumnDefinitions.Add(New ColumnDefinition With {.Width = New GridLength(1, GridUnitType.Star)})
            Row.ColumnDefinitions.Add(New ColumnDefinition With {.Width = New GridLength(180)})
            Grid.SetColumn(CurrentCombo, 1)
            Row.Children.Add(CurrentCheck)
            Row.Children.Add(CurrentCombo)
            PanPolicies.Children.Add(Row)

            Dim GroupKey = Group.Key
            AddHandler CurrentCheck.Change,
            Sub(Sender As Object, ByUser As Boolean)
                If _updatingPolicyUi OrElse Not ByUser OrElse _session Is Nothing OrElse _session.KeepAlive Then Return
                Dim CurrentGroup As PolicyGroup = Nothing
                If Not _session.Policies.Groups.TryGetValue(GroupKey, CurrentGroup) Then Return
                CurrentGroup.Enabled = CurrentCheck.Checked
                MarkPolicyChanged()
                StartPolicyRebuild()
            End Sub
            Dim PolicyDirty As Boolean = False
            AddHandler CurrentCombo.SelectionChanged,
            Sub(Sender As Object, E As SelectionChangedEventArgs)
                If _updatingPolicyUi OrElse _session Is Nothing OrElse _session.KeepAlive Then Return
                Dim Item = TryCast(CurrentCombo.SelectedItem, MyComboBoxItem)
                If Item Is Nothing Then Return
                Dim SelectedStrategy As UpdateStrategy
                If Not UpdatePlanner.TryParseStrategy(If(Item.Tag?.ToString(), ""), SelectedStrategy) Then Return
                Dim CurrentGroup As PolicyGroup = Nothing
                If Not _session.Policies.Groups.TryGetValue(GroupKey, CurrentGroup) Then Return
                CurrentGroup.Strategy = SelectedStrategy
                MarkPolicyChanged()
                PolicyDirty = True
                ' 下拉展开或键盘仍聚焦时不要销毁控件；关闭下拉或离开焦点后统一重算。
                If CurrentCombo.IsDropDownOpen OrElse CurrentCombo.IsKeyboardFocusWithin Then
                    _policyEditing = True
                    _rebuildRequested = True
                    LabPlanStatus.Text = "策略已修改，关闭下拉或离开控件后重新计算。"
                Else
                    _policyEditing = False
                    PolicyDirty = False
                    StartPolicyRebuild()
                End If
            End Sub
            AddHandler CurrentCombo.GotKeyboardFocus,
            Sub()
                If Not _updatingPolicyUi Then _policyEditing = True
            End Sub
            AddHandler CurrentCombo.DropDownOpened,
            Sub()
                If Not _updatingPolicyUi Then _policyEditing = True
            End Sub
            AddHandler CurrentCombo.DropDownClosed,
            Sub()
                _policyEditing = False
                If PolicyDirty OrElse _rebuildRequested Then
                    PolicyDirty = False
                    StartPolicyRebuild()
                End If
            End Sub
            AddHandler CurrentCombo.LostFocus,
            Sub()
                If CurrentCombo.IsDropDownOpen Then Return
                _policyEditing = False
                If PolicyDirty OrElse _rebuildRequested Then
                    PolicyDirty = False
                    StartPolicyRebuild()
                End If
            End Sub
        Next
        _updatingPolicyUi = False
        If FocusKey IsNot Nothing Then
            Dispatcher.BeginInvoke(New Action(
            Sub()
                For Each RowObject In PanPolicies.Children
                    Dim RowGrid = TryCast(RowObject, Grid)
                    If RowGrid Is Nothing Then Continue For
                    For Each ControlObject In RowGrid.Children
                        Dim PolicyControl = TryCast(ControlObject, FrameworkElement)
                        If PolicyControl Is Nothing OrElse PolicyControl.Tag Is Nothing Then Continue For
                        If Not String.Equals(PolicyControl.Tag.ToString(), FocusKey, StringComparison.Ordinal) Then Continue For
                        If FocusKind = "check" AndAlso TypeOf PolicyControl Is MyCheckBox Then
                            CType(PolicyControl, MyCheckBox).Focus()
                            Return
                        End If
                        If FocusKind = "combo" AndAlso TypeOf PolicyControl Is MyComboBox Then
                            CType(PolicyControl, MyComboBox).Focus()
                            Return
                        End If
                    Next
                Next
            End Sub))
        End If
    End Sub

    Private Sub MarkPolicyChanged()
        _policyVersion += 1
        If _session IsNot Nothing AndAlso Not _session.KeepAlive Then BtnApply.IsEnabled = True
    End Sub

    Private Sub InitialDeleteChanged(Sender As Object, ByUser As Boolean)
        If _updatingPolicyUi OrElse Not ByUser OrElse _session Is Nothing OrElse _session.KeepAlive Then Return
        _session.Policies.AllowInitialDelete = CheckInitialDelete.Checked
        MarkPolicyChanged()
        StartPolicyRebuild()
    End Sub

    Private Sub MapExtractChanged(Sender As Object, ByUser As Boolean)
        If _updatingPolicyUi OrElse Not ByUser OrElse _session Is Nothing OrElse _session.KeepAlive Then Return
        _session.Policies.MapExtract = CheckMapExtract.Checked
        MarkPolicyChanged()
        StartPolicyRebuild()
    End Sub

    Private Function DetailPriority(Change As PCLCS.IncrementalUpdate.UpdateChange) As Integer
        Select Case Change
            Case PCLCS.IncrementalUpdate.UpdateChange.Delete : Return 0
            Case PCLCS.IncrementalUpdate.UpdateChange.Modify : Return 1
            Case PCLCS.IncrementalUpdate.UpdateChange.Add : Return 2
            Case Else : Return 3
        End Select
    End Function

    Private Function PackageLoaderKind(Info As UpdatePackageInfo) As String
        Dim Raw = If(Info Is Nothing OrElse Info.Loader Is Nothing, "", Info.Loader.ToLowerInvariant())
        If Raw.Contains("neoforge") Then Return "NeoForge"
        If Raw.Contains("fabric") Then Return "Fabric"
        If Raw.Contains("quilt") Then Return "Quilt"
        If Raw.Contains("forge") Then Return "Forge"
        If Raw.Contains("liteloader") Then Return "LiteLoader"
        Return ""
    End Function

    Private Function InstanceLoaderText(Instance As McInstance) As String
        If Instance Is Nothing OrElse Instance.Version Is Nothing Then Return "未知"
        Dim Flags = Instance.Version.ModLoaders
        Dim Names As New List(Of String)
        If Flags.HasFlagF(ModLoaders.Forge) Then Names.Add("Forge")
        If Flags.HasFlagF(ModLoaders.NeoForge) Then Names.Add("NeoForge")
        If Flags.HasFlagF(ModLoaders.Fabric) Then Names.Add("Fabric")
        If Flags.HasFlagF(ModLoaders.LiteLoader) Then Names.Add("LiteLoader")
        Return If(Names.Count = 0, "原版（无加载器）", String.Join(" + ", Names))
    End Function

    Private Function LoaderMismatchText(Plan As UpdatePlan, Instance As McInstance) As String
        If Plan Is Nothing OrElse Plan.Package Is Nothing OrElse Instance Is Nothing OrElse Instance.Version Is Nothing Then Return ""
        Dim Kind = PackageLoaderKind(Plan.Package)
        If String.IsNullOrEmpty(Kind) Then Return ""
        Dim Flags = Instance.Version.ModLoaders
        Dim Matches As Boolean
        Select Case Kind
            Case "Forge" : Matches = Flags.HasFlagF(ModLoaders.Forge)
            Case "NeoForge" : Matches = Flags.HasFlagF(ModLoaders.NeoForge)
            Case "Fabric" : Matches = Flags.HasFlagF(ModLoaders.Fabric)
            Case "LiteLoader" : Matches = Flags.HasFlagF(ModLoaders.LiteLoader)
            Case Else : Matches = False
        End Select
        If Matches Then Return ""
        Return $"更新包需要 {Kind} 加载器，当前实例为 {InstanceLoaderText(Instance)}"
    End Function

    Private Function GroupSortOrder(Group As String) As Integer
        Select Case Group.ToLowerInvariant()
            Case "mods" : Return 0
            Case "config" : Return 1
            Case "saves" : Return 2
            Case "resourcepacks" : Return 3
            Case "shaderpacks" : Return 4
            Case "tacz" : Return 5
            Case "#root" : Return 6
            Case ".pclmaps" : Return 7
            Case Else : Return 50
        End Select
    End Function

    Private Function GroupTitle(Group As String) As String
        Select Case Group.ToLowerInvariant()
            Case "mods" : Return "Mod"
            Case "config" : Return "配置"
            Case "saves" : Return "存档"
            Case "resourcepacks" : Return "资源包"
            Case "shaderpacks" : Return "光影包"
            Case "tacz" : Return "TaCZ 枪包"
            Case "#root" : Return "根目录文件"
            Case ".pclmaps" : Return "地图缓存"
            Case Else : Return Group
        End Select
    End Function

    Private Sub StartPolicyRebuild()
        If _session Is Nothing OrElse _session.Plan Is Nothing Then Return
        If _session.KeepAlive Then
            LabPlanStatus.Text = "更新正在后台应用，完成后会自动刷新当前版本。"
            BtnApply.IsEnabled = False
            Return
        End If
        If _updatingPolicyUi Then Return
        If _policyEditing Then
            _rebuildRequested = True
            LabPlanStatus.Text = "策略选择提交后重新计算…"
            Return
        End If
        If BuildLoader.State = LoadState.Loading Then
            _rebuildRequested = True
            LabPlanStatus.Text = "正在重新计算，完成后会按最新策略再计算一次…"
            Return
        End If
        _rebuildRequested = False
        Dim Input As New PlanBuildInput With {
            .Session = _session,
            .Policies = ClonePolicies(_session.Policies),
            .Version = _policyVersion
        }
        LabPlanStatus.Text = "正在按当前策略重新计算…"
        WriteRunLog("开始重新计算更新计划（策略版本 " & _policyVersion & "）…")
        BuildLoader.Start(Input, IsForceRestart:=True)
    End Sub

    Private Function ClonePolicies(Source As UpdatePolicySet) As UpdatePolicySet
        Dim Result As New UpdatePolicySet With {
            .Groups = New Dictionary(Of String, PolicyGroup)(StringComparer.OrdinalIgnoreCase),
            .PathStrategies = New Dictionary(Of String, String)(StringComparer.OrdinalIgnoreCase)
        }
        For Each Pair In Source.Groups
            Result.Groups(Pair.Key) = New PolicyGroup With {
                .Key = Pair.Value.Key,
                .DisplayName = Pair.Value.DisplayName,
                .Enabled = Pair.Value.Enabled,
                .Strategy = Pair.Value.Strategy
            }
        Next
        For Each Pair In Source.PathStrategies
            Result.PathStrategies(Pair.Key) = Pair.Value
        Next
        Result.AllowInitialDelete = Source.AllowInitialDelete
        Result.MapExtract = Source.MapExtract
        Return Result
    End Function

    '================ 操作 ================

    Private Sub BtnSelectFile_Click(sender As Object, e As EventArgs) Handles BtnSelectFile.Click
        If PageInstanceLeft.Instance Is Nothing Then
            Hint("请先选择一个 Minecraft 版本！", HintType.Red)
            Return
        End If
        Dim Files = Dialogs.SelectFile("选择整合包更新包", False,
            filter:={({"eapack", "mrpack", "zip"}, "整合包更新包")})
        Dim FilePath = If(Files Is Nothing, Nothing, Files.FirstOrDefault())
        If String.IsNullOrEmpty(FilePath) Then Return
        ModPackUpdate.SubmitLocal(PageInstanceLeft.Instance, FilePath)
    End Sub

    Private Sub BtnOnline_Click(sender As Object, e As EventArgs) Handles BtnOnline.Click
        ModPackUpdate.OpenOnlinePicker(PageInstanceLeft.Instance)
    End Sub

    Private Sub BtnClearSelection_Click(sender As Object, e As EventArgs) Handles BtnClearSelection.Click
        ClearSelection(True)
    End Sub

    Private Sub BtnRefreshPlan_Click(sender As Object, e As EventArgs) Handles BtnRefreshPlan.Click
        If _session Is Nothing Then Return
        StartPolicyRebuild()
    End Sub

    Private Sub BtnCancel_Click(sender As Object, e As EventArgs) Handles BtnCancel.Click
        ClearSelection(True)
    End Sub

    Private Sub BtnDiagnostics_Click(sender As Object, e As EventArgs) Handles BtnDiagnostics.Click
        If _session Is Nothing OrElse _session.Plan Is Nothing Then Return
        Try
            Dim Plan = _session.Plan
            Dim Text As New System.Text.StringBuilder()
            Text.AppendLine("NSCL 整合包增量更新完整诊断")
            Text.AppendLine($"实例：{_session.Instance.Name}")
            Text.AppendLine($"更新包：{_session.Package.Info.DisplayName} {_session.Package.Info.Version}")
            Text.AppendLine($"新增 {Plan.AddCount}，覆盖 {Plan.ModifyCount}，删除 {Plan.DeleteCount}，跳过 {Plan.SkipCount}，不变 {Plan.UnchangedCount}")
            Text.AppendLine()
            Text.AppendLine("【全部错误】")
            If Plan.Errors.Count = 0 Then Text.AppendLine("（无）")
            For Each Item In Plan.Errors
                Text.AppendLine(Item)
            Next
            Text.AppendLine()
            Text.AppendLine("【全部警告】")
            If Plan.Warnings.Count = 0 Then Text.AppendLine("（无）")
            For Each Item In Plan.Warnings
                Text.AppendLine(Item)
            Next
            Text.AppendLine()
            Text.AppendLine("【全部变更明细】")
            For Each Entry In Plan.Entries.Where(Function(Item) Item.Change <> PCLCS.IncrementalUpdate.UpdateChange.Unchanged).
                                           OrderBy(Function(Item) DetailPriority(Item.Change)).ThenBy(Function(Item) Item.RelativePath)
                Text.AppendLine($"{Entry.Change}  {Entry.RelativePath}  [{UpdatePlanner.GetStrategyLabel(Entry.Strategy)}]  {Entry.Reason}")
            Next
            Clipboard.SetText(Text.ToString())
            Hint("完整错误、警告与变更明细已复制到剪贴板。", HintType.Green)
        Catch ex As Exception
            Logger.Error(ex, "复制完整更新诊断失败")
        End Try
    End Sub

    Private Sub BtnApply_Click(sender As Object, e As EventArgs) Handles BtnApply.Click
        If _session Is Nothing OrElse _session.Plan Is Nothing Then Return
        If _session.KeepAlive Then
            Hint("更新正在后台应用，请等待任务完成。", HintType.Blue)
            Return
        End If
        If BuildLoader.State = LoadState.Loading OrElse _rebuildRequested OrElse _policyEditing OrElse
           _policyVersion <> _planPolicyVersion Then
            _pendingApplyClick = True
            Hint("正在等待最新策略计算完成，完成后将继续应用。", HintType.Blue)
            If BuildLoader.State <> LoadState.Loading AndAlso Not _policyEditing Then StartPolicyRebuild()
            Return
        End If
        Dim Session = _session
        Dim Plan = Session.Plan
        If Not Plan.CanApply Then
            Hint("更新计划存在错误，不能应用：" & String.Join("；", Plan.Errors.Take(2)), HintType.Red)
            Return
        End If
        If Plan.AddCount + Plan.ModifyCount + Plan.DeleteCount = 0 Then
            Hint("当前已是最新内容，没有需要写入的文件。", HintType.Blue)
            Return
        End If
        If McInstanceLock.IsLocked(Session.Instance) Then
            Hint("该版本正在被其他任务占用，请稍后再试！", HintType.Red)
            Return
        End If
        Dim Message As New System.Text.StringBuilder()
        Message.AppendLine($"即将更新版本 {Session.Instance.Name}：")
        Message.AppendLine($"新增 {Plan.AddCount}，覆盖 {Plan.ModifyCount}，删除 {Plan.DeleteCount}，跳过 {Plan.SkipCount}。")
        Message.AppendLine($"变更目标下载 {StringUtils.FormatByteSize(Plan.DownloadBytes)}，变更目标包内读取 {StringUtils.FormatByteSize(Plan.PackageReadBytes)}。")
        Message.AppendLine("全量验签、地图解压和磁盘备份还会产生额外读写，不包含在上述变更目标估算中。")
        If Not PathUtils.IsSame(Session.Instance.PathIndie, Session.Instance.PathVersion) Then
            Message.AppendLine("该版本未开启版本隔离，本次更新将修改共享游戏目录，可能影响其他版本。")
        End If
        If Not Plan.HasPreviousManifest AndAlso Plan.DeleteCount > 0 Then
            Message.AppendLine("首次更新没有旧版本清单，且已允许「完全匹配」删除本地未管理文件；请确认没有需要保留的自装 Mod/资源包。")
        End If
        Dim ChangedMapCount = Plan.Entries.Where(Function(MapEntry) MapEntry.NeedsSource AndAlso MapEntry.Target IsNot Nothing AndAlso MapEntry.Target.MapArchive).Count()
        If ChangedMapCount > 0 Then
            Dim SavesPolicy As PolicyGroup = Nothing
            Dim SavesEnabled = Plan.Policies.Groups.TryGetValue("saves", SavesPolicy) AndAlso SavesPolicy.Enabled
            If Not Plan.Policies.MapExtract Then
                Message.AppendLine($"包含 {ChangedMapCount} 个地图压缩包：已关闭地图解压，只下载并保留 .pclmap 缓存。")
            ElseIf Not SavesEnabled Then
                Message.AppendLine($"包含 {ChangedMapCount} 个地图压缩包：存档策略未启用，不会解压写入 saves。")
            ElseIf SavesPolicy.Strategy = UpdateStrategy.SkipSame OrElse SavesPolicy.Strategy = UpdateStrategy.MergeKeys Then
                Message.AppendLine($"包含 {ChangedMapCount} 个地图压缩包：下载后按存档策略解压，只新增缺失的地图文件，不覆盖已有存档。")
            Else
                Message.AppendLine($"包含 {ChangedMapCount} 个地图压缩包：下载后按存档策略解压到 saves，会覆盖内容不同的同名地图文件，请确认存档策略。")
            End If
        End If
        Dim CurrentVersion = If(Session.Instance.Version Is Nothing, "", Session.Instance.Version.VanillaName)
        Dim PackageVersion = If(Plan.Package Is Nothing, "", Plan.Package.GameVersion)
        If Not String.IsNullOrEmpty(CurrentVersion) AndAlso Not String.IsNullOrEmpty(PackageVersion) AndAlso Not String.Equals(CurrentVersion, "Unknown", StringComparison.OrdinalIgnoreCase) AndAlso
           Not String.Equals(CurrentVersion, PackageVersion, StringComparison.OrdinalIgnoreCase) Then
            Message.AppendLine($"更新包面向 Minecraft {PackageVersion}，当前实例为 {CurrentVersion}；不会切换游戏版本。")
        End If
        Dim LoaderWarning = LoaderMismatchText(Plan, Session.Instance)
        If Not String.IsNullOrEmpty(LoaderWarning) Then Message.AppendLine(LoaderWarning & "；更新后 Mod 可能无法加载。")
        Message.AppendLine("应用前会再次校验签名、哈希与下载内容；写入前会备份，失败会自动回滚。")
        If MyMsgBox(Message.ToString(), "确认应用更新", "更新", "取消", IsWarn:=True) = 2 Then Return
        WriteRunLog("用户已确认应用更新。")
        WriteRunLog($"开始执行已确认的计划：新增 {Plan.AddCount}，覆盖 {Plan.ModifyCount}，删除 {Plan.DeleteCount}，跳过 {Plan.SkipCount}。")

        Dim Loaders As New List(Of LoaderBase)
        Loaders.Add(New LoaderTask(Of Integer, Integer)("检查游戏占用",
            Sub(Task As LoaderTask(Of Integer, Integer))
                ModPackUpdate.CheckGameNotRunning(Session.Instance)
            End Sub) With {.ProgressWeight = 0.2})
        Loaders.Add(New LoaderTask(Of Integer, Integer)("校验更新包",
            Sub(Task As LoaderTask(Of Integer, Integer))
                UpdateStager.VerifyAndStage(Session.Package, Plan, Sub(P) Task.Progress = P, Task.CreateCancellationToken())
            End Sub) With {.ProgressWeight = 1.0})
        Dim HasDownloads = Plan.Entries.Any(Function(Entry) Entry.NeedsSource AndAlso Entry.Target IsNot Nothing AndAlso
                                                          Entry.Target.Source = PCLCS.IncrementalUpdate.UpdateSourceKind.Download)
        If HasDownloads Then
            Loaders.Add(New LoaderTask(Of Integer, List(Of NetFile))("准备下载列表",
                Sub(Task As LoaderTask(Of Integer, List(Of NetFile)))
                    Task.Output = ModPackUpdate.PrepareDownloads(Session)
                End Sub) With {.ProgressWeight = 0.1})
            Loaders.Add(New LoaderDownload("下载更新的文件", New List(Of NetFile)) With {.ProgressWeight = 2.0})
        End If
        Loaders.Add(New LoaderTask(Of Integer, Integer)("校验更新文件",
            Sub(Task As LoaderTask(Of Integer, Integer))
                UpdateStager.VerifyStaged(Plan, Task.CreateCancellationToken())
            End Sub) With {.ProgressWeight = 0.5})
        Loaders.Add(New LoaderTask(Of Integer, Integer)("写入前复查游戏占用",
            Sub(Task As LoaderTask(Of Integer, Integer))
                '下载可能持续很久；真正写实例前必须再次检查，不能只依赖流水线起点的状态。
                ModPackUpdate.CheckGameNotRunning(Session.Instance)
            End Sub) With {.ProgressWeight = 0.1})
        Dim ApplyTask As New UpdateApplyTask(Plan, Session) With {.ProgressWeight = 2.0}
        Loaders.Add(ApplyTask)
        For Each StageLoader In Loaders
            AttachStageLog(StageLoader)
        Next

        Dim Loader As New DeferredCancelLoaderCombo(Of String)(Session.Instance.Name & " 整合包更新", Loaders) With {
            .OnStateChanged =
            Sub(CurrentLoader)
                Select Case CurrentLoader.State
                    Case LoadState.Finished
                        WriteRunLog("更新任务完成。")
                        If Session.LastReport IsNot Nothing Then
                            Dim R = Session.LastReport
                            WriteRunLog($"应用结果：新增 {R.Added}，覆盖 {R.Modified}，删除 {R.Deleted}，跳过 {R.Skipped}，地图解压 {R.MapExtracted}，地图跳过 {R.MapSkipped}。")
                            If R.Warnings IsNot Nothing Then
                                For Each WarningText In R.Warnings
                                    WriteRunLog("应用警告：" & WarningText, LogLevel.Warn)
                                Next
                            End If
                        End If
                        StopApplyProgress()
                        Dim NewInstance = ReloadInstanceAfterUpdate(Session.Instance)
                        If FrmInstanceUpdate Is Nothing Then
                            Session.KeepAlive = False
                            Session.Dispose()
                        Else
                            FrmInstanceUpdate.OnUpdateSuccess(NewInstance, Session.LastReport, Session)
                            FrmInstanceUpdate.ReleaseApplyingSession(Session)
                        End If
                        EndRunLog()
                    Case LoadState.Failed
                        WriteRunLog("更新任务失败。", LogLevel.Error, CurrentLoader.Error)
                        StopApplyProgress()
                        Session.KeepAlive = False
                        Dim FailedMatchesPage = _session Is Session AndAlso IsOnPageInstance(Session.Instance)
                        If FailedMatchesPage Then
                            RestoreApplyControls()
                            If FrmInstanceUpdate Is Nothing Then Session.Dispose() Else ReleaseApplyingSession(Session)
                            LabPlanStatus.Text = "更新失败，详情见上方执行日志。"
                        Else
                            If _session Is Session Then _session = Nothing
                            If _request IsNot Nothing AndAlso PathUtils.IsSame(_request.Instance.PathVersion, Session.Instance.PathVersion) Then _request = Nothing
                            If FrmInstanceUpdate Is Nothing Then Session.Dispose() Else ReleaseApplyingSession(Session)
                            If IsVisible AndAlso _session Is Nothing AndAlso _request Is Nothing Then ShowIdle()
                        End If
                        MyMsgBox(If(CurrentLoader.Error Is Nothing, "未知错误", CurrentLoader.Error.GetDisplay(True)),
                            CurrentLoader.Name & "失败", IsWarn:=True)
                    Case LoadState.Canceled
                        WriteRunLog("更新任务已取消，任务状态已进入终态。", LogLevel.Warn)
                        If ApplyTask.WasCanceled Then
                            WriteRunLog("应用器已响应取消并完成事务回滚。", LogLevel.Warn)
                        ElseIf ApplyTask.State <> LoadState.Finished Then
                            WriteRunLog("取消发生在写入步骤之前，无需文件回滚。", LogLevel.Warn)
                        End If
                        StopApplyProgress()
                        Session.KeepAlive = False
                        Dim CanceledMatchesPage = _session Is Session AndAlso IsOnPageInstance(Session.Instance)
                        If CanceledMatchesPage Then
                            RestoreApplyControls()
                            If FrmInstanceUpdate Is Nothing Then Session.Dispose() Else ReleaseApplyingSession(Session)
                            LabPlanStatus.Text = "更新已取消；已完成的写入由应用事务回滚，详细过程见上方日志。"
                        Else
                            If _session Is Session Then _session = Nothing
                            If _request IsNot Nothing AndAlso PathUtils.IsSame(_request.Instance.PathVersion, Session.Instance.PathVersion) Then _request = Nothing
                            If FrmInstanceUpdate Is Nothing Then Session.Dispose() Else ReleaseApplyingSession(Session)
                            If IsVisible AndAlso _session Is Nothing AndAlso _request Is Nothing Then ShowIdle()
                        End If
                        Hint(CurrentLoader.Name & "已取消！", HintType.Blue)
                End Select
            End Sub
        }

        Dim Worker As New RedoableWorker(Sub() Loader.WaitForExit(Session.Instance.PathVersion))
        If Not McInstanceLock.TryAcquire(Worker, Session.Instance) Then
            Hint("该版本正在被其他任务占用，无法开始更新！", HintType.Red)
            Return
        End If
        '从 Worker 启动起，页面切换不得提前释放更新包；任务结束后再由页面或任务释放。
        Session.KeepAlive = True
        StartApplyProgress(Loader)
        Try
            Worker.Start()
        Catch ex As Exception
            Session.KeepAlive = False
            StopApplyProgress()
            RestoreApplyControls()
            WriteRunLog("启动更新任务失败。", LogLevel.Error, ex)
            Throw
        End Try
        LoaderTaskbarAdd(Loader)
        FrmMain.BtnExtraDownload.ShowRefresh()
        FrmMain.BtnExtraDownload.Ribble()
    End Sub

    Private Function ReloadInstanceAfterUpdate(OldInstance As McInstance) As McInstance
        Dim NewInstance = New McInstance(OldInstance.PathVersion).Load()
        WriteIni(McFolderSelected & "PCL.ini", "InstanceCache", "")
        If PageInstanceLeft.Instance IsNot Nothing AndAlso PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, OldInstance.PathVersion) Then
            PageInstanceLeft.Instance = NewInstance
        End If
        If McInstanceSelected IsNot Nothing AndAlso PathUtils.IsSame(McInstanceSelected.PathVersion, OldInstance.PathVersion) Then
            McInstanceSelected = NewInstance
        End If
        LoaderFolderRun(McInstanceListLoader, McFolderSelected, LoaderFolderRunType.ForceRun, MaxDepth:=1, ExtraPath:="versions\")
        Return NewInstance
    End Function

End Class
