Imports System.IO
Imports System.Text
Imports System.Text.RegularExpressions

''' <summary>
''' 一次整合包更新的执行日志。完整内容写入 NSCL\UpdateLogs，摘要同时写入 NSCL 主日志。
''' </summary>
Public Class UpdateRunLog
    Implements IDisposable

    Public ReadOnly RunId As String
    Public ReadOnly FilePath As String
    Public Property FileAvailable As Boolean
    Public Property FileError As String
    Public Event LineWritten(Line As String)

    Private ReadOnly _gate As New Object()
    Private _writer As StreamWriter
    Private _disposed As Boolean

    Public Sub New()
        RunId = Date.Now.ToString("yyyyMMdd-HHmmss-fff")
        FilePath = ""
        Try
            Dim Folder = Paths.BaseThenName & "UpdateLogs\"
            DirectoryUtils.Create(Folder)
            FilePath = Folder & "Update-" & RunId & ".log"
            '逐文件明细可能有数千条；关闭逐行同步刷新，在阶段结束、查看文件和释放时统一刷新。
            _writer = New StreamWriter(FilePath, False, New UTF8Encoding(False)) With {.AutoFlush = False}
            FileAvailable = True
        Catch ex As Exception
            ' 磁盘/权限问题不能中断更新主流程；UI 仍可通过事件显示日志。
            FileAvailable = False
            FileError = ex.Message
            _writer = Nothing
        End Try
    End Sub

    Public Sub Write(Message As String, Optional Level As LogLevel = LogLevel.Info, Optional Ex As Exception = Nothing, Optional MirrorToPcl As Boolean = True)
        Dim Raw = If(Ex Is Nothing, If(Message, ""), If(String.IsNullOrEmpty(Message), Ex.GetDisplay(True), Message & "：" & Ex.GetDisplay(True)))
        Dim Text As String
        Try
            Text = Sanitize(Raw)
        Catch
            '脱敏失败时不能把可能含凭据的原文写入日志。
            Text = "[日志文本处理失败，内容已隐藏]"
        End Try
        Dim Line = $"[{Date.Now:HH:mm:ss.fff}] [{Level}] {Text}"
        SyncLock _gate
            If _disposed Then Return
            If _writer IsNot Nothing Then
                Try
                    _writer.WriteLine(Line)
                    If Level = LogLevel.Warn OrElse Level = LogLevel.Error Then _writer.Flush()
                Catch WriteError As Exception
                    Try
                        _writer.Dispose()
                    Catch
                    End Try
                    _writer = Nothing
                    FileAvailable = False
                    FileError = WriteError.Message
                End Try
            End If
        End SyncLock
        If MirrorToPcl Then
            Try
                ' NSCL 主日志保留阶段/错误等摘要，逐文件明细不写入 Log1，避免刷爆主动日志。
                Logger.Log("[Update:" & RunId & "] " & Text, Level, LogBehavior.None)
            Catch
            End Try
        End If
        Try
            RaiseEvent LineWritten(Line)
        Catch
        End Try
    End Sub

    ''' <summary>把缓冲区中的日志立即写入磁盘，便于执行期间打开日志文件。</summary>
    Public Sub Flush()
        SyncLock _gate
            If _disposed OrElse _writer Is Nothing Then Return
            Try
                _writer.Flush()
            Catch WriteError As Exception
                Try
                    _writer.Dispose()
                Catch
                End Try
                _writer = Nothing
                FileAvailable = False
                FileError = WriteError.Message
            End Try
        End SyncLock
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
            Text = Regex.Replace(Text, "(?i)(Authorization\s*:\s*)(Bearer|Basic)\s+[^\s]+", "$1$2 [redacted]")
            Text = Regex.Replace(Text, "(?i)\b(x-api-key|api[_-]?key|access[_-]?token|client[_-]?token|refresh[_-]?token)\s*[:=]\s*[^\s,;]+", "$1=[redacted]")
        Catch
        End Try
        Return Text
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        SyncLock _gate
            If _disposed Then Return
            _disposed = True
            If _writer IsNot Nothing Then
                Try
                    _writer.Dispose()
                Catch
                End Try
                _writer = Nothing
            End If
        End SyncLock
    End Sub

End Class
