Imports System.Threading
Imports PCLCS.IncrementalUpdate

''' <summary>
''' 应用更新任务。用户取消时只请求取消令牌，不立刻把任务置为取消；
''' UpdateApplier 会在完成回滚后抛出取消异常，此时才暴露取消状态，避免提前释放实例锁。
''' </summary>
Public Class UpdateApplyTask
    Inherits LoaderTask(Of Integer, ApplyReport)

    Private ReadOnly _plan As UpdatePlan
    Private ReadOnly _session As UpdateSession

    Public ReadOnly Property CancelSource As New CancellationTokenSource
    Public Property WasCanceled As Boolean
    Public Property Failure As Exception

    Public Sub New(Plan As UpdatePlan, Session As UpdateSession)
        MyBase.New()
        Me.Name = "应用更新"
        Me.LoadDelegate = AddressOf Run
        _plan = Plan
        _session = Session
    End Sub

    Public Overrides Sub Cancel()
        CancelSource.Cancel()
    End Sub

    Private Sub Run(Task As LoaderTask(Of Integer, ApplyReport))
        Try
            CancelSource.Token.ThrowIfCancellationRequested()
            Dim Report = UpdateApplier.Apply(_plan, Sub(P) Task.Progress = P, CancelSource.Token)
            _session.LastReport = Report
            Task.Output = Report
        Catch ex As OperationCanceledException
            WasCanceled = True
            Task.Output = Nothing
            State = LoadState.Canceled
        Catch ex As Exception
            Failure = ex
            Throw
        End Try
    End Sub
End Class

''' <summary>
''' 任务组合取消时等待真正在写入实例的子任务（特别是应用/回滚）结束，
''' 再把组合本身置为取消；这样 PCL 的版本锁不会在回滚尚未完成时释放。
''' </summary>
Public Class DeferredCancelLoaderCombo(Of T)
    Inherits LoaderCombo(Of T)

    Private _cancelRequested As Integer
    Private ReadOnly _stateGate As New Object()

    Public Sub New(Name As String, Loaders As IEnumerable(Of LoaderBase))
        MyBase.New(Name, Loaders)
    End Sub

    Public Overrides Sub Start(Optional Input As Object = Nothing, Optional IsForceRestart As Boolean = False)
        '取消可能发生在 Worker 尚未 Start 的 Waiting 窗口；此后不得再启动子任务。
        SyncLock _stateGate
            If _cancelRequested = 1 Then
                MyBase.Cancel()
                Return
            End If
            MyBase.Start(Input, IsForceRestart)
        End SyncLock
    End Sub

    Public Overrides Sub Cancel()
        SyncLock _stateGate
            If State <> LoadState.Loading AndAlso State <> LoadState.Waiting Then Return
            If Interlocked.Exchange(_cancelRequested, 1) = 1 Then Return
            If State = LoadState.Waiting Then
                '直接进入取消终态；即使随后 Worker 调 Start，也会被上面的守卫拦下。
                MyBase.Cancel()
                Return
            End If
        End SyncLock
        RunInThread(
        Sub()
            For Each Loader In Loaders
                Loader.Cancel()
            Next
            Do
                For Each Loader In Loaders
                    If Loader.State = LoadState.Loading Then Loader.Cancel()
                Next
                If Not Loaders.Any(Function(Loader) Loader.State = LoadState.Loading) Then Exit Do
                Thread.Sleep(20)
            Loop
            Thread.Sleep(25)
            Dim FailedLoader = Loaders.FirstOrDefault(Function(Loader) Loader.State = LoadState.Failed)
            If FailedLoader IsNot Nothing Then
                MyBase.Failed(New Exception(FailedLoader.Name & "失败", FailedLoader.Error))
                Return
            End If
            If State <> LoadState.Loading Then Return
            If Loaders.All(Function(Loader) Loader.State = LoadState.Finished) Then
                State = LoadState.Finished
            Else
                MyBase.Cancel()
            End If
        End Sub)
    End Sub

    Public Overrides Sub Failed(Ex As Exception)
        '取消竞态中若子任务最后失败（例如回滚失败），不能把组合继续显示为“已取消”。
        If State = LoadState.Canceled Then
            [Error] = Ex
            State = LoadState.Failed
            FrmMain.BtnExtraDownload.ShowRefresh()
            Return
        End If
        MyBase.Failed(Ex)
    End Sub
End Class
