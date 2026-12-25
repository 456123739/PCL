Imports System.IO
Imports System.Text
Imports System.Text.RegularExpressions

''' <summary>
''' 一次整合包更新的执行日志。完整内容写入 PCL\UpdateLogs，摘要同时写入 PCL 主日志。
''' </summary>
Public Class UpdateRunLog
    Implements IDisposable

    Public ReadOnly RunId As String
    Public ReadOnly FilePath As String
    Public Event LineWritten(Line As String)

    Private ReadOnly _gate As New Object()
    Private ReadOnly _writer As StreamWriter
    Private _disposed As Boolean

    Public Sub New(InstanceName As String)
        RunId = Date.Now.ToString("yyyyMMdd-HHmmss-fff")
        Dim Folder = Paths.BaseThenName & "UpdateLogs\"
        DirectoryUtils.Create(Folder)
        FilePath = Folder & "Update-" & RunId & ".log"
        _writer = New StreamWriter(FilePath, False, New UTF8Encoding(False)) With {.AutoFlush = True}
        Write("====== 整合包更新日志 ======")
        Write("实例：" & If(InstanceName, ""))
    End Sub

    Public Sub Write(Message As String, Optional Level As LogLevel = LogLevel.Info, Optional Ex As Exception = Nothing)
        Dim Raw = If(Ex Is Nothing, If(Message, ""), If(String.IsNullOrEmpty(Message), Ex.GetDisplay(True), Message & "：" & Ex.GetDisplay(True)))
        Dim Text = Sanitize(Raw)
        Dim Line = $"[{Date.Now:HH:mm:ss.fff}] [{Level}] {Text}"
        SyncLock _gate
            If _disposed Then Return
            _writer.WriteLine(Line)
        End SyncLock
        ' PCL 主日志保留摘要，方便在日志页和反馈中查看；显式关闭默认弹窗行为。
        Logger.Log("[Update:" & RunId & "] " & Text, Level, LogBehavior.None)
        RaiseEvent LineWritten(Line)
    End Sub

    Private Shared Function Sanitize(Text As String) As String
        If String.IsNullOrEmpty(Text) Then Return ""
        Text = FilterUserName(FilterAccessToken(Text, "*"c), "*"c)
        Try
            Text = Regex.Replace(Text, "https?://[^\s""'<>]+",
                Function(M As Match) As String
                    Try
                        Dim ParsedUri As New Uri(M.Value)
                        Return ParsedUri.Scheme & "://" & ParsedUri.Host & ParsedUri.AbsolutePath
                    Catch
                        Return "[url]"
                    End Try
                End Function)
        Catch
        End Try
        Return Text
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        SyncLock _gate
            If _disposed Then Return
            _disposed = True
            _writer.Dispose()
        End SyncLock
    End Sub

End Class
