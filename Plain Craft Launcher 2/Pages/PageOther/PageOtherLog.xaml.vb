Imports System.IO
Imports System.Text
Imports System.Windows.Threading

Public Class PageOtherLog
    Implements IRefreshable

    Private Const MaxTailBytes As Integer = 256 * 1024
    Private Const MaxTailLines As Integer = 2000

    Private Class McInstanceOption
        Public Name As String
        Public Root As String
        Public Overrides Function ToString() As String
            Return Name
        End Function
    End Class

    Private Class McLogOption
        Public Label As String
        Public FilePath As String
        Public IsWatcher As Boolean
        Public Overrides Function ToString() As String
            Return Label
        End Function
    End Class

    Private _showMc As Boolean
    Private _syncing As Boolean
    Private _timer As DispatcherTimer
    Private _lastKey As String = ""
    Private _lastLength As Long = -1
    Private _lastWrite As DateTime
    Private _lastText As String = ""
    Private _lastSourcePath As String = ""
    Private _hasLogContent As Boolean
    Private _visibilityHooked As Boolean

    Private Sub PageOtherLog_Loaded(sender As Object, e As RoutedEventArgs) Handles Me.Loaded
        EnsureTimer()
        If Not _visibilityHooked Then
            AddHandler Me.IsVisibleChanged, AddressOf PageOtherLog_IsVisibleChanged
            _visibilityHooked = True
        End If
        RefreshLists()
        UpdateSourceUi(False)
        UpdateTimerState()
        RefreshLog(True)
    End Sub

    Private Sub PageOtherLog_PageEnter() Handles Me.PageEnter
        EnsureTimer()
        RefreshLists()
        UpdateSourceUi(False)
        UpdateTimerState()
        RefreshLog(False)
    End Sub

    Private Sub PageOtherLog_PageExit() Handles Me.PageExit
        If _timer IsNot Nothing Then _timer.Stop()
    End Sub

    Private Sub PageOtherLog_IsVisibleChanged(sender As Object, e As DependencyPropertyChangedEventArgs)
        EnsureTimer()
        UpdateTimerState()
    End Sub

    Private Sub PageOtherLog_Unloaded(sender As Object, e As RoutedEventArgs) Handles Me.Unloaded
        If _timer IsNot Nothing Then _timer.Stop()
    End Sub

    Private Sub EnsureTimer()
        If _timer IsNot Nothing Then Return
        _timer = New DispatcherTimer With {.Interval = TimeSpan.FromSeconds(1)}
        AddHandler _timer.Tick, AddressOf LogTimerTick
    End Sub

    Private Sub UpdateTimerState()
        If _timer Is Nothing Then Return
        If IsVisible AndAlso CheckAutoRefresh.Checked Then
            If Not _timer.IsEnabled Then _timer.Start()
        Else
            _timer.Stop()
        End If
    End Sub

    Private Sub LogTimerTick(sender As Object, e As EventArgs)
        If Not IsVisible Then
            _timer.Stop()
            Return
        End If
        Dim OwnerWindow = Window.GetWindow(Me)
        If OwnerWindow IsNot Nothing AndAlso OwnerWindow.WindowState = WindowState.Minimized Then Return
        If TextLog.IsKeyboardFocusWithin OrElse TextLog.SelectionLength > 0 Then Return
        RefreshLog(False)
    End Sub

    Private Sub BtnSourcePcl_Click(sender As Object, e As EventArgs) Handles BtnSourcePcl.Click
        _showMc = False
        UpdateSourceUi(True)
    End Sub

    Private Sub BtnSourceMc_Click(sender As Object, e As EventArgs) Handles BtnSourceMc.Click
        _showMc = True
        UpdateSourceUi(True)
    End Sub

    Private Sub UpdateSourceUi(Refresh As Boolean)
        _syncing = True
        PanPcl.Visibility = If(_showMc, Visibility.Collapsed, Visibility.Visible)
        PanMc.Visibility = If(_showMc, Visibility.Visible, Visibility.Collapsed)
        BtnSourcePcl.ColorType = If(_showMc, MyButton.ColorState.Normal, MyButton.ColorState.Highlight)
        BtnSourceMc.ColorType = If(_showMc, MyButton.ColorState.Highlight, MyButton.ColorState.Normal)
        _syncing = False
        If Refresh Then RefreshLog(True)
    End Sub

    Private Sub RefreshLists()
        _syncing = True
        Try
            RefreshPclFileList()
            RefreshMcInstanceList()
        Finally
            _syncing = False
        End Try
        RefreshMcFileList()
    End Sub

    Private Sub RefreshPclFileList()
        Dim PreviousPath = ""
        Dim PreviousItem = TryCast(ComboPclLog.SelectedItem, MyComboBoxItem)
        If PreviousItem IsNot Nothing AndAlso PreviousItem.Tag IsNot Nothing Then PreviousPath = PreviousItem.Tag.ToString()
        ComboPclLog.Items.Clear()
        Dim FilePaths As New List(Of String)
        For Index = 1 To 5
            Dim LogPath = Paths.BaseThenName & "Log" & Index & ".txt"
            If Not File.Exists(LogPath) AndAlso Index > 1 Then Continue For
            FilePaths.Add(LogPath)
        Next
        Dim UpdateLogFolder = Paths.BaseThenName & "UpdateLogs\"
        Try
            If Directory.Exists(UpdateLogFolder) Then
                Dim UpdateFiles = Directory.GetFiles(UpdateLogFolder, "Update-*.log").OrderByDescending(Function(Item) IO.File.GetLastWriteTimeUtc(Item)).Take(20).ToList()
                For Each UpdateFile In UpdateFiles
                    FilePaths.Add(UpdateFile)
                Next
            End If
        Catch
            '更新日志目录不可读时仍应显示 PCL 主日志。
        End Try
        For Each LogPath In FilePaths
            Dim Label = If(LogPath.StartsWith(UpdateLogFolder, StringComparison.OrdinalIgnoreCase), "更新日志：" & IO.Path.GetFileName(LogPath), IO.Path.GetFileName(LogPath))
            If Not File.Exists(LogPath) Then Label &= "（尚未生成）"
            ComboPclLog.Items.Add(New MyComboBoxItem With {
                .Content = Label,
                .Tag = LogPath
            })
        Next
        If ComboPclLog.Items.Count = 0 Then
            ComboPclLog.SelectedIndex = -1
            Return
        End If
        Dim Selected = False
        For Index = 0 To ComboPclLog.Items.Count - 1
            Dim Item = TryCast(ComboPclLog.Items(Index), MyComboBoxItem)
            If Item IsNot Nothing AndAlso Item.Tag IsNot Nothing AndAlso PathUtils.IsSame(Item.Tag.ToString(), PreviousPath) Then
                ComboPclLog.SelectedIndex = Index
                Selected = True
                Exit For
            End If
        Next
        If Not Selected Then ComboPclLog.SelectedIndex = 0
    End Sub

    Private Sub RefreshMcInstanceList()
        Dim PreviousRoot = If(GetSelectedInstanceOption()?.Root, "")
        Dim CurrentRoot = GetInstanceRoot(McInstanceSelected)
        Dim Options As New List(Of McInstanceOption)
        Dim Seen As New HashSet(Of String)(StringComparer.OrdinalIgnoreCase)
        AddInstanceOption(McInstanceSelected, Options, Seen)
        AddInstanceOption(PageInstanceLeft.Instance, Options, Seen)
        Try
            If McInstanceList IsNot Nothing Then
                For Each Pair In McInstanceList
                    If Pair.Value Is Nothing Then Continue For
                    For Each Instance In Pair.Value
                        AddInstanceOption(Instance, Options, Seen)
                    Next
                Next
            End If
        Catch
            '版本列表可能正在后台刷新；已收集到的项仍然可用。
        End Try
        ComboMcInstance.Items.Clear()
        For Each LogOption In Options
            ComboMcInstance.Items.Add(New MyComboBoxItem With {.Content = LogOption.Name, .Tag = LogOption})
        Next
        If Options.Count = 0 Then
            ComboMcInstance.SelectedIndex = -1
            Return
        End If
        Dim PreferRoot = If(Not String.IsNullOrEmpty(PreviousRoot), PreviousRoot, CurrentRoot)
        For Index = 0 To Options.Count - 1
            If Not String.IsNullOrEmpty(PreferRoot) AndAlso PathUtils.IsSame(Options(Index).Root, PreferRoot) Then
                ComboMcInstance.SelectedIndex = Index
                Return
            End If
        Next
        ComboMcInstance.SelectedIndex = 0
    End Sub

    Private Sub AddInstanceOption(Instance As McInstance, Options As List(Of McInstanceOption), Seen As HashSet(Of String))
        If Instance Is Nothing Then Return
        Dim Root = GetInstanceRoot(Instance)
        If String.IsNullOrEmpty(Root) Then Return
        If Not Seen.Add(Root) Then Return
        Options.Add(New McInstanceOption With {.Name = Instance.Name, .Root = Root})
    End Sub

    Private Function GetInstanceRoot(Instance As McInstance) As String
        If Instance Is Nothing Then Return ""
        Try
            Return Instance.PathIndie
        Catch
            Return ""
        End Try
    End Function

    Private Function GetSelectedInstanceOption() As McInstanceOption
        Dim Item = TryCast(ComboMcInstance.SelectedItem, MyComboBoxItem)
        If Item Is Nothing Then Return Nothing
        Return TryCast(Item.Tag, McInstanceOption)
    End Function

    Private Sub RefreshMcFileList()
        If _syncing Then Return
        _syncing = True
        Try
            Dim PreviousPath = ""
            Dim PreviousWatcher = False
            Dim PreviousItem = TryCast(ComboMcFile.SelectedItem, MyComboBoxItem)
            Dim PreviousOption = TryCast(PreviousItem?.Tag, McLogOption)
            If PreviousOption IsNot Nothing Then
                PreviousPath = PreviousOption.FilePath
                PreviousWatcher = PreviousOption.IsWatcher
            End If
            ComboMcFile.Items.Clear()
            Dim Options = GetMcLogOptions(GetSelectedInstanceOption())
            If Options.Count = 0 Then
                ComboMcFile.SelectedIndex = -1
                Return
            End If
            Dim Selected As Boolean = False
            For Index = 0 To Options.Count - 1
                Dim LogOption = Options(Index)
                ComboMcFile.Items.Add(New MyComboBoxItem With {.Content = LogOption.Label, .Tag = LogOption})
                If Not Selected AndAlso LogOption.IsWatcher = PreviousWatcher AndAlso
                   (LogOption.IsWatcher OrElse String.IsNullOrEmpty(PreviousPath) OrElse PathUtils.IsSame(LogOption.FilePath, PreviousPath)) Then
                    ComboMcFile.SelectedIndex = Index
                    Selected = True
                End If
            Next
            If Not Selected Then ComboMcFile.SelectedIndex = 0
        Finally
            _syncing = False
        End Try
    End Sub

    Private Function GetMcLogOptions(InstanceOption As McInstanceOption) As List(Of McLogOption)
        Dim Options As New List(Of McLogOption)
        If InstanceOption Is Nothing Then Return Options
        Dim Root = InstanceOption.Root
        Options.Add(New McLogOption With {.Label = "latest.log", .FilePath = Path.Combine(Root, "logs", "latest.log")})
        Dim DebugPath = Path.Combine(Root, "logs", "debug.log")
        If File.Exists(DebugPath) Then Options.Add(New McLogOption With {.Label = "debug.log", .FilePath = DebugPath})
        Try
            Dim CrashFolder = Path.Combine(Root, "crash-reports")
            If Directory.Exists(CrashFolder) Then
                Dim CrashFile = Directory.GetFiles(CrashFolder, "*.txt", SearchOption.TopDirectoryOnly).
                    OrderByDescending(Function(Path) File.GetLastWriteTimeUtc(Path)).FirstOrDefault()
                If Not String.IsNullOrEmpty(CrashFile) Then
                    Options.Add(New McLogOption With {.Label = "最新崩溃报告：" & Path.GetFileName(CrashFile), .FilePath = CrashFile})
                End If
            End If
        Catch
            '崩溃报告列表只是附加信息，读取失败不影响 latest.log。
        End Try
        If IsWatcherForRoot(Root) Then
            Dim Pid = -1
            Try
                Pid = McLaunchWatcher.GameProcess.Id
            Catch
            End Try
            Options.Add(New McLogOption With {
                .Label = "本次启动捕获（最近 500 行" & If(Pid > 0, "，PID " & Pid, "") & "）",
                .FilePath = Path.Combine(Root, "logs", "latest.log"),
                .IsWatcher = True
            })
        End If
        Return Options
    End Function

    Private Function IsWatcherForRoot(Root As String) As Boolean
        If McLaunchWatcher Is Nothing OrElse McLaunchWatcher.Instance Is Nothing Then Return False
        Try
            Return PathUtils.IsSame(McLaunchWatcher.Instance.PathIndie, Root)
        Catch
            Return False
        End Try
    End Function

    Private Sub ComboPclLog_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboPclLog.SelectionChanged
        If Not _syncing Then RefreshLog(True)
    End Sub

    Private Sub ComboMcInstance_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboMcInstance.SelectionChanged
        If _syncing Then Return
        RefreshMcFileList()
        RefreshLog(True)
    End Sub

    Private Sub ComboMcFile_SelectionChanged(sender As Object, e As SelectionChangedEventArgs) Handles ComboMcFile.SelectionChanged
        If Not _syncing Then RefreshLog(True)
    End Sub

    Private Sub BtnRefreshLog_Click(sender As Object, e As EventArgs) Handles BtnRefreshLog.Click
        RefreshLists()
        RefreshLog(True)
    End Sub

    Private Sub BtnCopyLog_Click(sender As Object, e As EventArgs) Handles BtnCopyLog.Click
        If Not _hasLogContent Then
            Hint("当前没有可复制的日志内容。", HintType.Blue)
            Return
        End If
        ClipboardSet(TextLog.Text)
    End Sub

    Private Sub BtnOpenLog_Click(sender As Object, e As EventArgs) Handles BtnOpenLog.Click
        Dim SourcePath = _lastSourcePath
        If String.IsNullOrEmpty(SourcePath) Then
            Hint("当前没有可打开的日志文件。", HintType.Blue)
            Return
        End If
        Dim Target = If(File.Exists(SourcePath), SourcePath, Path.GetDirectoryName(SourcePath))
        If String.IsNullOrEmpty(Target) Then Return
        OpenExplorer(Target)
    End Sub

    Private Sub CheckAutoRefresh_Change(sender As Object, ByUser As Boolean) Handles CheckAutoRefresh.Change
        If ByUser Then UpdateTimerState()
    End Sub

    Public Sub Refresh() Implements IRefreshable.Refresh
        RefreshLists()
        RefreshLog(True)
    End Sub

    Private Sub RefreshLog(Force As Boolean)
        If _syncing Then Return
        Dim SourcePath As String = Nothing
        Dim SourceLabel As String = Nothing
        Dim WatcherSource As Boolean = False
        Dim InstanceName As String = Nothing
        If Not _showMc Then
            Dim Item = TryCast(ComboPclLog.SelectedItem, MyComboBoxItem)
            If Item Is Nothing Then
                ShowEmptyLog("尚未找到 PCL 日志文件。启动器日志通常位于 PCL\Log1.txt。", "")
                Return
            End If
            SourcePath = If(Item.Tag Is Nothing, "", Item.Tag.ToString())
            SourceLabel = If(Item.Content Is Nothing, "", Item.Content.ToString())
        Else
            Dim LogOption = TryCast(TryCast(ComboMcFile.SelectedItem, MyComboBoxItem)?.Tag, McLogOption)
            If LogOption Is Nothing Then
                ShowEmptyLog("未选择 Minecraft 日志。请选择游戏版本，或先启动一次游戏。", "")
                Return
            End If
            SourcePath = LogOption.FilePath
            SourceLabel = LogOption.Label
            WatcherSource = LogOption.IsWatcher
            InstanceName = GetSelectedInstanceOption()?.Name
        End If
        If String.IsNullOrEmpty(SourcePath) Then
            ShowEmptyLog("日志路径无效。", "")
            Return
        End If
        _lastSourcePath = SourcePath
        BtnOpenLog.IsEnabled = WatcherSource OrElse File.Exists(SourcePath)

        If WatcherSource Then
            Dim WatcherKey = "watcher:" & SourcePath
            If Not Force AndAlso WatcherKey = _lastKey AndAlso TextLog.Text = _lastText Then Return
            Dim Lines As String() = Array.Empty(Of String)()
            Try
                If McLaunchWatcher IsNot Nothing Then Lines = McLaunchWatcher.LatestLog.ToArray()
            Catch
            End Try
            Dim Text = String.Join(vbCrLf, Lines)
            SetLogText(Text, WatcherKey, -1, Date.MinValue, Force)
            LabLogPath.Text = If(String.IsNullOrEmpty(InstanceName), "", InstanceName & " · ") & SourceLabel & " · " & SourcePath
            LabLogHint.Text = "来自启动监视器的内存缓冲（最近 500 行）；完整游戏日志请查看 logs\latest.log。"
            Return
        End If

        If Not File.Exists(SourcePath) Then
            ShowEmptyLog(If(_showMc, "尚未找到该版本的 Minecraft 日志。请启动一次游戏后再查看。", "尚未找到 PCL 日志文件。"),
                SourcePath)
            LabLogPath.Text = If(String.IsNullOrEmpty(InstanceName), "", InstanceName & " · ") & SourcePath
            Return
        End If
        Dim Info As FileInfo
        Try
            Info = New FileInfo(SourcePath)
        Catch
            ShowEmptyLog("无法读取日志文件信息。", SourcePath)
            Return
        End Try
        Dim Key = SourcePath
        If Not Force AndAlso Key = _lastKey AndAlso Info.Length = _lastLength AndAlso Info.LastWriteTimeUtc = _lastWrite Then
            UpdateLogLabels(SourceLabel, InstanceName)
            Return
        End If
        Dim TruncatedBytes As Boolean = False
        Dim TruncatedLines As Boolean = False
        Dim LogText As String
        Try
            LogText = ReadLogTail(SourcePath, MaxTailBytes, MaxTailLines, TruncatedBytes, TruncatedLines)
        Catch ex As Exception
            LabLogHint.Text = "读取日志失败：" & ex.Message
            Return
        End Try
        If String.IsNullOrEmpty(LogText) Then
            SetLogText("", Key, Info.Length, Info.LastWriteTimeUtc, Force)
            LabLogHint.Text = "日志文件目前为空。"
        Else
            SetLogText(LogText, Key, Info.Length, Info.LastWriteTimeUtc, Force)
            Dim TruncatedParts As New List(Of String)
            If TruncatedBytes Then TruncatedParts.Add("仅显示末尾 " & (MaxTailBytes / 1024) & " KiB")
            If TruncatedLines Then TruncatedParts.Add("仅显示末尾 " & MaxTailLines & " 行")
            LabLogHint.Text = "最后修改：" & Info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") &
                              If(TruncatedParts.Count > 0, " · " & String.Join("，", TruncatedParts) & "（完整内容请打开文件）", " · 已显示完整内容")
        End If
        UpdateLogLabels(SourceLabel, InstanceName)
        UpdateTimerState()
    End Sub

    Private Sub UpdateLogLabels(SourceLabel As String, InstanceName As String)
        LabLogPath.Text = If(String.IsNullOrEmpty(InstanceName), "", InstanceName & " · ") & SourceLabel & " · " & _lastSourcePath
    End Sub

    Private Sub ShowEmptyLog(Message As String, SourcePath As String)
        _lastKey = ""
        _lastText = ""
        _hasLogContent = False
        TextLog.Text = Message
        _lastSourcePath = SourcePath
        BtnOpenLog.IsEnabled = Not String.IsNullOrEmpty(SourcePath) AndAlso File.Exists(SourcePath)
        If _showMc Then
            LabLogPath.Text = If(String.IsNullOrEmpty(GetSelectedInstanceOption()?.Name), "", GetSelectedInstanceOption().Name & " · ") & SourcePath
        Else
            LabLogPath.Text = SourcePath
        End If
        LabLogHint.Text = ""
    End Sub

    Private Sub SetLogText(Text As String, Key As String, Length As Long, WriteTime As DateTime, Force As Boolean)
        Dim WasAtEnd = TextLog.ExtentHeight <= 0 OrElse
                       TextLog.VerticalOffset + TextLog.ViewportHeight >= TextLog.ExtentHeight - 4
        If Not Force AndAlso Text = _lastText Then
            _lastKey = Key
            _lastLength = Length
            _lastWrite = WriteTime
            _hasLogContent = Not String.IsNullOrEmpty(Text)
            If WasAtEnd Then ScrollLogToEnd()
            Return
        End If
        TextLog.Text = Text
        _lastText = Text
        _hasLogContent = Not String.IsNullOrEmpty(Text)
        _lastKey = Key
        _lastLength = Length
        _lastWrite = WriteTime
        If Force OrElse WasAtEnd Then ScrollLogToEnd()
    End Sub

    Private Sub ScrollLogToEnd()
        Dispatcher.BeginInvoke(New Action(Sub() TextLog.ScrollToEnd()))
    End Sub

    Private Function ReadLogTail(Path As String, MaxBytes As Integer, MaxLines As Integer, ByRef TruncatedBytes As Boolean, ByRef TruncatedLines As Boolean) As String
        TruncatedBytes = False
        TruncatedLines = False
        Using Stream As New FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite Or FileShare.Delete)
            Dim Length = Stream.Length
            If Length <= 0 Then Return ""
            Dim Start = If(Length > MaxBytes, Length - MaxBytes, 0L)
            If Start > 0 Then TruncatedBytes = True
            Dim Count = CInt(Length - Start)
            Dim Buffer(Count - 1) As Byte
            Stream.Seek(Start, SeekOrigin.Begin)
            Dim ReadCount = 0
            While ReadCount < Count
                Dim Read = Stream.Read(Buffer, ReadCount, Count - ReadCount)
                If Read <= 0 Then Exit While
                ReadCount += Read
            End While
            If ReadCount = 0 Then Return ""
            Dim Text = Encoding.UTF8.GetString(Buffer, 0, ReadCount).TrimStart(ChrW(&HFEFF))
            If Start > 0 Then
                Dim FirstLineBreak = Text.IndexOf(ChrW(10))
                Text = If(FirstLineBreak >= 0, Text.Substring(FirstLineBreak + 1), "")
            End If
            Text = Text.Replace(vbCrLf, vbLf).Replace(vbCr, vbLf)
            Dim Lines = Text.Split(New Char() {ChrW(10)}, StringSplitOptions.None)
            If Lines.Length > MaxLines Then
                Text = String.Join(vbLf, Lines.Skip(Lines.Length - MaxLines).ToArray())
                TruncatedLines = True
            Else
                Text = String.Join(vbLf, Lines)
            End If
            Text = Text.TrimEnd(ChrW(13), ChrW(10))
            Return Text
        End Using
    End Function

End Class
