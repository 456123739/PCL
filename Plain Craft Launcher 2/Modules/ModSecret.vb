'由于包含加解密等安全信息，本文件中的部分代码已被删除

Imports Microsoft.Win32

Friend Module ModSecret

    '标注 PCL 的不同分支，仅用于替换标记
    Public Const VersionBranchMain As String = "EasierX"
    '与原版 PCL 共用注册表和账号存储，便于直接复用已登录的账号缓存
    Public Const RegFolder As String = "PCL"
    '本改版不内置也不读取微软登录 Client ID；正版登录只复用原版 PCL 已保存的未过期缓存
    Public Const OAuthClientId As String = ""
    'CurseForge API Key
    Public CurseForgeAPIKey As String = If(Environment.GetEnvironmentVariable("PCL_CURSEFORGE_API_KEY"), "")
    '用于匿名数据收集的腾讯云日志服务上报 URL，形如 https://{region}.cls.tencentcs.com/track?topic_id={topic_id}
    Public Const ClsBaseUrl As String = ""

#Region "网络鉴权"

    '2.99 公开源代码将此项设为 False，关闭了下载页、版本修改与整合包安装。
    '该开关在公开代码中不涉及任何密钥，仅控制 MC 下载入口；本改版恢复为正常开启。
    Public Const HasDeveloperKey As Boolean = True

    Friend Function SecretCdnSign(UrlWithMark As String) As String
        If Not UrlWithMark.EndsWithF("{CDN}") Then Return UrlWithMark
        Return UrlWithMark.Replace("{CDN}", "").Replace(" ", "%20")
    End Function
    ''' <summary>
    ''' 设置 Headers 的 UA、Referer。
    ''' </summary>
    Friend Sub SecretHeadersSign(Url As String, ByRef Req As HttpRequestMessage, Optional SimulateBrowserHeaders As Boolean = False)
        If Not Req.Headers.UserAgent.Any Then
            If Url.Contains("baidupcs.com") OrElse Url.Contains("baidu.com") Then
                Req.Headers.Add("User-Agent", "LogStatistic")  '#4951
            ElseIf SimulateBrowserHeaders Then
                Req.Headers.Add("User-Agent", $"PCL2/{VersionBaseName}.{CInt(BuildType)} Mozilla/5.0 AppleWebKit/537.36 Chrome/63.0.3239.132 Safari/537.36")
            Else
                Req.Headers.Add("User-Agent", $"PCL2/{VersionBaseName}.{CInt(BuildType)}")
            End If
        End If
        If Not SimulateBrowserHeaders Then Req.Headers.Add("Referer", $"http://{VersionCode}.open.pcl2.server/")
        If Url.Contains("api.curseforge.com") OrElse Url.Contains("forgecdn.net") Then Req.Headers.Add("x-api-key", CurseForgeAPIKey)
    End Sub

#End Region

#Region "主题"

    'NSCL 水墨青初始色阶（与 ThemeRefresh 实际生成值一致）；最终颜色由 ThemeRefresh 根据所选主题重新生成
    Public Color1 As New MyColor(49, 57, 58)
    Public Color2 As New MyColor(42, 96, 104)
    Public Color3 As New MyColor(54, 124, 133)
    Public Color4 As New MyColor(66, 152, 163)
    Public Color5 As New MyColor(143, 202, 209)
    Public Color6 As New MyColor(208, 233, 236)
    Public Color7 As New MyColor(232, 244, 245)
    Public Color8 As New MyColor(241, 248, 249)
    Public ColorBg0 As New MyColor(117, 174, 182)
    Public ColorBg1 As New MyColor(190, Color7)
    Public ColorGray1 As New MyColor(64, 64, 64)
    Public ColorGray2 As New MyColor(115, 115, 115)
    Public ColorGray3 As New MyColor(140, 140, 140)
    Public ColorGray4 As New MyColor(166, 166, 166)
    Public ColorGray5 As New MyColor(204, 204, 204)
    Public ColorGray6 As New MyColor(235, 235, 235)
    Public ColorGray7 As New MyColor(240, 240, 240)
    Public ColorGray8 As New MyColor(245, 245, 245)
    Public ColorSemiTransparent As New MyColor(1, Color8)

    Public ThemeNow As Integer = -1
    Public ColorHue As Integer = 187, ColorSat As Integer = 42, ColorLightAdjust As Integer = -10, ColorHueTopbarDelta As OneOf(Of Integer, Integer()) = 8
    Public ThemeDontClick As Integer = 0

    Public Sub ThemeRefresh(Optional NewTheme As Integer = -1)
        Try
            If ThemeNow = NewTheme AndAlso NewTheme >= 0 Then Return
            If NewTheme >= 0 Then ThemeNow = NewTheme

            'PCL 公开源码中主题映射与解锁系统被移除，这里恢复完整主题选择。
            If ThemeNow < 0 Then ThemeNow = Settings.Get(Of Integer)("UiLauncherTheme")
            Select Case ThemeNow
                Case 0 '水墨青（NSCL 默认）
                    ApplyThemeParams(187, 42, -10, 8)
                Case 1 '甜柠青
                    ApplyThemeParams(165, 64, 0, 15)
                Case 2 '小草绿
                    ApplyThemeParams(110, 58, 0, 10)
                Case 3 '菠萝黄
                    ApplyThemeParams(45, 75, 0, 12)
                Case 4 '橡木棕
                    ApplyThemeParams(28, 55, 0, 8)
                Case 5 '玄素黑
                    ApplyThemeParams(0, 0, 0, 0)
                Case 6 '铁杆粉
                    ApplyThemeParams(335, 65, 0, 12)
                Case 7 '神秘紫
                    ApplyThemeParams(270, 62, 0, 15)
                Case 8 '秋仪金
                    ApplyThemeParams(38, 70, 0, 10)
                Case 9 '活跃橙
                    ApplyThemeParams(22, 80, 0, 10)
                Case 10 '跳票红
                    ApplyThemeParams(0, 70, 0, 10)
                Case 11 '极客蓝
                    ApplyThemeParams(210, 76, 0, 8)
                Case 12 '滑稽彩：定时器会持续刷新色相
                    ApplyThemeParams(CInt((GetTimeMs() \ 40) Mod 360), 85, 0, 30)
                Case 13 '欧皇彩：每次刷新随机取色
                    ApplyThemeParams(RandomInteger(0, 359), 85, 0, 45)
                Case 14 '自定义
                    ApplyThemeParams(Settings.Get(Of Integer)("UiLauncherHue"), Settings.Get(Of Integer)("UiLauncherSat"),
                                     Settings.Get(Of Integer)("UiLauncherLight") - 20, Settings.Get(Of Integer)("UiLauncherDelta"))
                Case Else
                    ApplyThemeParams(187, 42, -10, 8)
            End Select

            Color1 = New MyColor().FromHSL2(ColorHue, ColorSat * 0.2, 25 + ColorLightAdjust * 0.3)
            Color2 = New MyColor().FromHSL2(ColorHue, ColorSat, 45 + ColorLightAdjust)
            Color3 = New MyColor().FromHSL2(ColorHue, ColorSat, 55 + ColorLightAdjust)
            Color4 = New MyColor().FromHSL2(ColorHue, ColorSat, 65 + ColorLightAdjust)
            Color5 = New MyColor().FromHSL2(ColorHue, ColorSat, 80 + ColorLightAdjust * 0.4)
            Color6 = New MyColor().FromHSL2(ColorHue, ColorSat, 91 + ColorLightAdjust * 0.1)
            Color7 = New MyColor().FromHSL2(ColorHue, ColorSat, 95)
            Color8 = New MyColor().FromHSL2(ColorHue, ColorSat, 97)
            ColorBg0 = Color4 * 0.4 + Color5 * 0.4 + ColorGray4 * 0.2
            ColorBg1 = New MyColor(190, Color7)

            ColorSemiTransparent = New MyColor(1, Color8)
            Application.Current.Resources("ColorBrush1") = New SolidColorBrush(Color1)
            Application.Current.Resources("ColorBrush2") = New SolidColorBrush(Color2)
            Application.Current.Resources("ColorBrush3") = New SolidColorBrush(Color3)
            Application.Current.Resources("ColorBrush4") = New SolidColorBrush(Color4)
            Application.Current.Resources("ColorBrush5") = New SolidColorBrush(Color5)
            Application.Current.Resources("ColorBrush6") = New SolidColorBrush(Color6)
            Application.Current.Resources("ColorBrush7") = New SolidColorBrush(Color7)
            Application.Current.Resources("ColorBrush8") = New SolidColorBrush(Color8)
            Application.Current.Resources("ColorBrushBg0") = New SolidColorBrush(ColorBg0)
            Application.Current.Resources("ColorBrushBg1") = New SolidColorBrush(ColorBg1)
            Application.Current.Resources("ColorObject1") = CType(Color1, Color)
            Application.Current.Resources("ColorObject2") = CType(Color2, Color)
            Application.Current.Resources("ColorObject3") = CType(Color3, Color)
            Application.Current.Resources("ColorObject4") = CType(Color4, Color)
            Application.Current.Resources("ColorObject5") = CType(Color5, Color)
            Application.Current.Resources("ColorObject6") = CType(Color6, Color)
            Application.Current.Resources("ColorObject7") = CType(Color7, Color)
            Application.Current.Resources("ColorObject8") = CType(Color8, Color)
            Application.Current.Resources("ColorObjectBg0") = CType(ColorBg0, Color)
            Application.Current.Resources("ColorObjectBg1") = CType(ColorBg1, Color)
            ThemeRefreshMain()
        Catch ex As Exception
            Logger.Error(ex, "刷新主题颜色失败", LogBehavior.Toast)
        End Try
    End Sub
    ''' <summary>
    ''' 应用主题的色相、饱和度、亮度微调与顶部渐变幅度。
    ''' </summary>
    Private Sub ApplyThemeParams(Hue As Integer, Sat As Integer, LightAdjust As Integer, TopbarDelta As Integer)
        ColorHue = Hue
        ColorSat = Sat
        ColorLightAdjust = LightAdjust
        ColorHueTopbarDelta = TopbarDelta
    End Sub

    ''' <summary>
    ''' 计算 sRGB 相对亮度，用于顶栏白字的 WCAG 对比度保护。
    ''' </summary>
    Private Function GetRelativeLuminance(C As MyColor) As Double
        'WPF 最终会把通道量化为 8 位，这里先取整，保证判定的对比度就是实际渲染值。
        Dim RR = MyColor.ClampToByte(C.R) / 255.0
        Dim GG = MyColor.ClampToByte(C.G) / 255.0
        Dim BB = MyColor.ClampToByte(C.B) / 255.0
        RR = If(RR <= 0.04045, RR / 12.92, ((RR + 0.055) / 1.055) ^ 2.4)
        GG = If(GG <= 0.04045, GG / 12.92, ((GG + 0.055) / 1.055) ^ 2.4)
        BB = If(BB <= 0.04045, BB / 12.92, ((BB + 0.055) / 1.055) ^ 2.4)
        Return 0.2126 * RR + 0.7152 * GG + 0.0722 * BB
    End Function

    Private Function GetWhiteContrast(C As MyColor) As Double
        Return 1.05 / (GetRelativeLuminance(C) + 0.05)
    End Function

    ''' <summary>
    ''' 将顶栏亮度限制在白色标题文字仍可读的范围（所有渐变色标至少 4.5:1，留少量余量）。
    ''' </summary>
    Private Function GetSafeTopbarLight(Deltas As Integer(), RequestedBase As Integer) As Integer
        Try
            For Candidate As Integer = RequestedBase To 0 Step -1
                Dim Safe As Boolean = True
                For i = 0 To 2
                    If GetWhiteContrast(New MyColor().FromHSL2(ColorHue + Deltas(i), ColorSat, Candidate)) < 4.6 Then
                        Safe = False
                        Exit For
                    End If
                Next
                If Safe AndAlso GetWhiteContrast(New MyColor().FromHSL2(ColorHue + Deltas(1), ColorSat, Candidate + 6)) < 4.6 Then Safe = False
                If Safe Then Return Candidate
            Next
        Catch ex As Exception
            Logger.Warn(ex, "计算安全顶栏亮度失败")
        End Try
        Return 0
    End Function
    Public Sub ThemeRefreshMain()
        RunInUi(
        Sub()
            If Not FrmMain.IsLoaded Then Return
            '顶部条背景
            Dim Brush = New LinearGradientBrush With {.EndPoint = New Point(1, 0), .StartPoint = New Point(0, 0)}
            Dim Deltas = ColorHueTopbarDelta.Switch(Function(d) New Integer() {-d, 0, d}, Function(d) d)
            Dim TopbarLight As Integer = GetSafeTopbarLight(Deltas, 48 + ColorLightAdjust)
            Brush.GradientStops.Add(New GradientStop With {.Offset = 0, .Color = New MyColor().FromHSL2(ColorHue + Deltas(0), ColorSat, TopbarLight)})
            Brush.GradientStops.Add(New GradientStop With {.Offset = 0.5, .Color = New MyColor().FromHSL2(ColorHue + Deltas(1), ColorSat, TopbarLight + 6)})
            Brush.GradientStops.Add(New GradientStop With {.Offset = 1, .Color = New MyColor().FromHSL2(ColorHue + Deltas(2), ColorSat, TopbarLight)})
            FrmMain.PanTitle.Background = Brush
            FrmMain.PanTitle.Background.Freeze()
            '主页面背景
            If Settings.Get(Of Boolean)("UiBackgroundColorful") Then
                Brush = New LinearGradientBrush With {.EndPoint = New Point(0.1, 1), .StartPoint = New Point(0.9, 0)}
                Brush.GradientStops.Add(New GradientStop With {.Offset = -0.1, .Color = New MyColor().FromHSL2(ColorHue - 15, ColorSat * 0.8, 91)})
                Brush.GradientStops.Add(New GradientStop With {.Offset = 0.4, .Color = New MyColor().FromHSL2(ColorHue, ColorSat * 0.8, 91)})
                Brush.GradientStops.Add(New GradientStop With {.Offset = 1.1, .Color = New MyColor().FromHSL2(ColorHue + 15, ColorSat * 0.8, 91)})
                FrmMain.PanForm.Background = Brush
            Else
                FrmMain.PanForm.Background = New MyColor(245, 245, 245)
            End If
            FrmMain.PanForm.Background.Freeze()
        End Sub)
    End Sub
    'NSCL 将全部主题（含原版隐藏主题）默认开放，不再依赖赞助或反馈解锁。
    Friend Sub ThemeCheckAll(EffectSetup As Boolean)
    End Sub
    Friend Function ThemeCheckOne(Id As Integer) As Boolean
        Return True
    End Function
    Friend Function ThemeUnlock(Id As Integer, Optional ShowDoubleHint As Boolean = True, Optional UnlockHint As String = Nothing) As Boolean
        Return False '主题已全部开放，不再弹出旧的解锁提示
    End Function

#End Region

#Region "更新"

    Friend Sub UpdateCheckByButton()
        ModLauncherUpdate.CheckByButton()
    End Sub

    Friend IsUpdateWaitingRestart As Boolean = False
    Public Sub UpdateRestart(TriggerRestartAndByEnd As Boolean)
        ModLauncherUpdate.RestartForUpdate(TriggerRestartAndByEnd)
    End Sub
    Public Sub UpdateReplace(ProcessId As Integer, OldFileName As String, NewFileName As String, TriggerRestart As Boolean, ExpectedSha256 As String)
        ModLauncherUpdate.ReplaceExecutable(ProcessId, OldFileName, NewFileName, TriggerRestart, ExpectedSha256)
    End Sub

    Friend Function DownloadLatestPCL(TargetBuildType As BuildTypes, LoaderToSyncProgress As LoaderBase) As String
        Return ModLauncherUpdate.EnsureLatestOfficialExecutable(TargetBuildType, LoaderToSyncProgress)
    End Function

#End Region

#Region "联网配置"

    ''' <summary>
    ''' 联网获取的配置信息。
    ''' 若获取失败或仍在获取中，可能为 Nothing。
    ''' </summary>
    Public ServerConfig As JObject

    Public ServerLoader As New LoaderTask(Of Integer, Integer)("NSCL 配置更新", Sub() Logger.Info("该版本中不包含更新通知功能……"), Priority:=ThreadPriority.BelowNormal) With
        {.ReloadTimeout = 1000 * 60 * 60} '超时 1 小时

#End Region

#Region "赞助等级"

    Public ReadOnly Property CurrentRank As DonationRank
        Get
            Return DonationRank.None
        End Get
    End Property

    Public Sub InputPotatoCode(IsUpdating As Boolean)
    End Sub
    Friend Sub GeneratePotatoCode()
    End Sub

    ''' <summary>
    ''' 获取设备识别码。
    ''' </summary>
    Friend Function GetIdentify() As String
        '必须与原版 PCL 的算法保持一致，否则无法解密原版保存在注册表中的账号缓存。
        Try
            If ModBase.ApplicationStartTick < 1 Then Return "0000-0000-0000-0000"

            Dim LastConfig As String
            Try
                LastConfig = RegistryUtils.TryRead("HKEY_LOCAL_MACHINE\SYSTEM\HardwareConfig", "LastConfig", "Unknown").ToString().ToUpperInvariant().Trim("{"c, "}"c)
            Catch ex As Exception
                Logger.Warn(ex, "获取主板标识码失败")
                LastConfig = "Unknown"
            End Try

            Dim Seed As String
            Try
                Seed = Settings.Get(Of String)("Identify")
            Catch ex As Exception
                Seed = ""
            End Try
            If Seed.Length < 3 Then
                '共享原版注册表中已有数据但识别码读不到时，绝不生成新种子覆盖原版识别码（否则原版加密数据无法解密）。
                If HasExistingSharedRegistry() Then
                    Logger.Error("检测到原版 PCL 的共享注册表数据，但无法读取设备识别码；为避免破坏原版账号与设置，本次不会生成新的识别码。请先运行原版 PCL 2.99.2.0 完成初始化。", LogBehavior.Toast)
                    Return "0000-0000-0000-0000"
                End If
                Seed = ModBase.GetTimeMs().ToString() & My.Computer.Info.AvailablePhysicalMemory.ToString()
                Settings.Set("Identify", Seed)
            End If

            Dim Hash As String = (LastConfig & Seed).GetStableHashCode().ToString("X").EnsureLength("7"c, 16)
            Return Hash.Substring(4, 4) & "-" & Hash.Substring(12, 4) & "-" & Hash.Substring(0, 4) & "-" & Hash.Substring(8, 4)
        Catch ex As Exception
            Logger.Error(ex, "获取设备识别码失败，将无法复用原版 PCL 的加密登录缓存", LogBehavior.Alert)
            Return "0000-0000-0000-0000"
        End Try
    End Function
    ''' <summary>共享的原版 PCL 注册表是否已经存在任何数据。</summary>
    Private Function HasExistingSharedRegistry() As Boolean
        Try
            Using SharedKey = Registry.CurrentUser.OpenSubKey("Software\PCL")
                Return SharedKey IsNot Nothing AndAlso SharedKey.ValueCount > 0
            End Using
        Catch
            '无法确认时按“已存在”处理，避免在读取异常时覆盖原版识别码。
            Return True
        End Try
    End Function

#End Region

End Module
