Imports System.Collections.Concurrent
Imports System.Diagnostics
Imports System.Threading

' ==========================================================
' 録画・配信の出力部品
'
'   カメラ映像 → [エンコード用FFmpeg] → H.264 → H264Broadcaster ─→ [録画用FFmpeg]（再圧縮なし）
'                                                              └→ [配信用FFmpeg]（再圧縮なし）
'
'   圧縮は1回だけ。録画と配信は別プロセスなので、片方の入切や障害がもう片方に影響しない。
' ==========================================================

''' <summary>FFmpeg プロセスを1本管理する部品</summary>
Friend Class FfmpegRunner
    Private _proc As Process
    Private ReadOnly _errLock As New Object()
    Private ReadOnly _errLines As New List(Of String)()

    Public ReadOnly Property Name As String
    Public ReadOnly Property IsHardware As Boolean
    Public ReadOnly Property StartedAt As DateTime = DateTime.Now

    Private Sub New(name As String, isHardware As Boolean)
        Me.Name = name
        Me.IsHardware = isHardware
    End Sub

    ''' <summary>FFmpeg を起動する。起動できない場合は例外を投げる。</summary>
    Public Shared Function Start(name As String, args As String, workingDir As String, Optional isHardware As Boolean = False, Optional readOutput As Boolean = False) As FfmpegRunner
        Dim info As New ProcessStartInfo(System.IO.Path.Combine(Application.StartupPath, "ffmpeg.exe"), args)
        info.WorkingDirectory = workingDir
        info.UseShellExecute = False
        info.CreateNoWindow = True
        info.RedirectStandardInput = True
        info.RedirectStandardError = True
        info.RedirectStandardOutput = readOutput

        Dim runner As New FfmpegRunner(name, isHardware)
        Dim p As New Process() With {.StartInfo = info}
        AddHandler p.ErrorDataReceived, Sub(sender, e) runner.AddError(e.Data)
        Try
            p.Start()
        Catch
            p.Dispose()
            Throw
        End Try
        p.BeginErrorReadLine()
        runner._proc = p
        Return runner
    End Function

    Public Sub AddError(line As String)
        If String.IsNullOrWhiteSpace(line) Then Return
        SyncLock _errLock
            _errLines.Add(line)
            If _errLines.Count > 20 Then _errLines.RemoveAt(0)
        End SyncLock
        Debug.WriteLine($"[ffmpeg {Name}] {line}")
    End Sub

    Public ReadOnly Property LastError As String
        Get
            ' 終了済みなら、エラー出力を最後まで読み切ってから返す
            Try
                If _proc.HasExited Then _proc.WaitForExit()
            Catch ex As Exception
            End Try
            SyncLock _errLock
                Return String.Join(" / ", _errLines)
            End SyncLock
        End Get
    End Property

    Public ReadOnly Property IsAlive As Boolean
        Get
            Try
                Return Not _proc.HasExited
            Catch ex As Exception
                Return False
            End Try
        End Get
    End Property

    Public ReadOnly Property Output As System.IO.Stream
        Get
            Return _proc.StandardOutput.BaseStream
        End Get
    End Property

    ''' <summary>エラー出力から「エンコーダが使えなかった」と判断できるか</summary>
    Public Function LooksLikeEncoderFailure() As Boolean
        Dim msg As String = LastError.ToLowerInvariant()
        Return msg.Contains("error while opening encoder") OrElse
               msg.Contains("unknown encoder") OrElse
               msg.Contains("frame to the encoder") OrElse
               msg.Contains("error encoding a frame")
    End Function

    ''' <summary>FFmpeg へデータを渡す。timeoutMs 以内に受け取らなければ、固まったとみなして止める。</summary>
    Public Function Write(buffer As Byte(), size As Integer, timeoutMs As Integer) As Boolean
        Try
            If _proc.StandardInput.BaseStream.WriteAsync(buffer, 0, size).Wait(timeoutMs) Then Return True
            AddError("FFmpegが応答しないため停止しました")
            Kill()
        Catch ex As Exception
            ' FFmpeg が終了した場合もここに来る（呼び出し側が IsAlive で検知する）
        End Try
        Return False
    End Function

    Public Sub Kill()
        Try
            _proc.Kill()
            _proc.WaitForExit(2000)
        Catch ex As Exception
        End Try
    End Sub

    ''' <summary>
    ''' 入力を閉じて自然終了させる（MP4 が正しく閉じられる）。時間内に終わらない場合だけ強制終了する。
    ''' </summary>
    Public Sub StopGracefully(timeoutMs As Integer)
        Try
            _proc.StandardInput.Close()
        Catch ex As Exception
        End Try
        Try
            If Not _proc.WaitForExit(timeoutMs) Then Kill()
        Catch ex As Exception
        End Try
    End Sub

    Public Sub Release()
        _proc.Dispose()
    End Sub
End Class

''' <summary>
''' エンコード済みの H.264 を NAL 単位に区切り、登録された出力（録画・配信）へ配る。
''' 途中から加わった出力には、次のキーフレームから送り始める。
''' </summary>
Friend Class H264Broadcaster
    Private Const NAL_IDR As Integer = 5
    Private Const NAL_SPS As Integer = 7
    Private Const NAL_PPS As Integer = 8

    Private ReadOnly _lock As New Object()
    Private ReadOnly _sessions As New List(Of OutputSession)()
    Private _completed As Boolean = False

    Private _buf(1024 * 1024 - 1) As Byte
    Private _len As Integer = 0
    Private _scan As Integer = 0

    Private _sps As Byte() = Nothing
    Private ReadOnly _pps As New List(Of Byte())()
    Private _headersSent As Boolean = False

    ''' <summary>出力を登録する。エンコーダが既に終了していれば False。</summary>
    Public Function Add(session As OutputSession) As Boolean
        SyncLock _lock
            If _completed Then Return False
            _sessions.Add(session)
            Return True
        End SyncLock
    End Function

    Public Sub Remove(session As OutputSession)
        SyncLock _lock
            _sessions.Remove(session)
        End SyncLock
    End Sub

    ''' <summary>エンコーダの出力を最後まで読み、配り続ける（専用スレッドで実行）</summary>
    Public Sub Pump(source As System.IO.Stream)
        Try
            Dim chunk(65535) As Byte
            Dim n As Integer = source.Read(chunk, 0, chunk.Length)
            While n > 0
                Append(chunk, n)
                n = source.Read(chunk, 0, chunk.Length)
            End While
            If _len > 0 Then Dispatch(0, _len) ' 最後の NAL
        Catch ex As Exception
            BasFunction.WriteLog("エンコード済み映像の読み取りが中断しました: " & ex.Message)
        Finally
            SyncLock _lock
                _completed = True
                For Each s In _sessions
                    s.CompleteInput()
                Next
            End SyncLock
        End Try
    End Sub

    ' 受け取ったデータをつなげ、開始コード（00 00 01）の位置で区切る
    Private Sub Append(data As Byte(), count As Integer)
        If _len + count > _buf.Length Then ReDim Preserve _buf(Math.Max(_buf.Length * 2, _len + count) - 1)
        Buffer.BlockCopy(data, 0, _buf, _len, count)
        _len += count

        Dim nalStart As Integer = 0
        Dim i As Integer = Math.Max(_scan, 3)
        While i + 2 < _len
            If _buf(i) = 0 AndAlso _buf(i + 1) = 0 AndAlso _buf(i + 2) = 1 Then
                ' 4バイトの開始コード（00 00 00 01）なら、先頭の 0 も次の NAL に含める
                Dim cut As Integer = If(_buf(i - 1) = 0, i - 1, i)
                If cut > nalStart Then Dispatch(nalStart, cut - nalStart)
                nalStart = cut
                i += 3
            Else
                i += 1
            End If
        End While

        ' 未確定の NAL を先頭へ詰める
        If nalStart > 0 Then
            Buffer.BlockCopy(_buf, nalStart, _buf, 0, _len - nalStart)
            _len -= nalStart
            i -= nalStart
        End If
        _scan = i
    End Sub

    Private Sub Dispatch(start As Integer, count As Integer)
        Dim header As Integer = start
        While header < start + count AndAlso _buf(header) = 0
            header += 1
        End While
        header += 1 ' 開始コードの 01 の次が NAL ヘッダー
        If header >= start + count Then Return

        Dim nal(count - 1) As Byte
        Buffer.BlockCopy(_buf, start, nal, 0, count)
        Dim nalType As Integer = _buf(header) And &H1F

        If nalType = NAL_SPS Then
            _sps = nal
            _pps.Clear()
            _headersSent = True
        ElseIf nalType = NAL_PPS Then
            _pps.Add(nal)
        End If

        ' 1フレームが複数に分割される場合があるので、キーフレームの「先頭」だけを開始点にする
        Dim isKeyStart As Boolean = nalType = NAL_IDR AndAlso header + 1 < start + count AndAlso (_buf(header + 1) And &H80) <> 0

        SyncLock _lock
            For Each s In _sessions
                If isKeyStart AndAlso _sps IsNot Nothing AndAlso (Not s.Started OrElse Not _headersSent) Then
                    ' SPS/PPS を最初の1回しか出さないエンコーダ（AMF等）があるため、キーフレームごとに補う
                    s.Offer(_sps)
                    For Each p In _pps
                        s.Offer(p)
                    Next
                    s.Started = True
                End If
                If s.Started Then s.Offer(nal)
            Next
        End SyncLock
        If isKeyStart Then _headersSent = False
    End Sub
End Class

''' <summary>録画または配信の、1回分の出力（FFmpeg 1本と送信待ちデータ）</summary>
Friend Class OutputSession
    ' 送信待ちがこの量を超えたら、出力先が追いつかないとみなす（8Mbps で約 60 秒分）
    Private Const MAX_PENDING_BYTES As Long = 64L * 1024 * 1024

    Private ReadOnly _runner As FfmpegRunner
    Private ReadOnly _source As H264Broadcaster
    Private ReadOnly _writeTimeoutMs As Integer
    Private ReadOnly _pending As New BlockingCollection(Of Byte())()
    Private _pendingBytes As Long = 0
    Private _overflowed As Boolean = False
    Private _writeStarted As Long = 0 ' 書き込み中なら開始時刻、それ以外は 0
    Private ReadOnly _writer As Task

    ''' <summary>キーフレームからの送信を始めたか（H264Broadcaster が管理する）</summary>
    Public Property Started As Boolean = False

    Public Sub New(runner As FfmpegRunner, source As H264Broadcaster, writeTimeoutMs As Integer)
        _runner = runner
        _source = source
        _writeTimeoutMs = writeTimeoutMs
        _writer = Task.Factory.StartNew(AddressOf WriteLoop, TaskCreationOptions.LongRunning)
        If Not source.Add(Me) Then CompleteInput()
    End Sub

    Public ReadOnly Property IsAlive As Boolean
        Get
            Return _runner.IsAlive
        End Get
    End Property

    Public ReadOnly Property LastError As String
        Get
            Return _runner.LastError
        End Get
    End Property

    ''' <summary>エンコーダ側が終わり、これ以上データが来ない状態か</summary>
    Public ReadOnly Property InputCompleted As Boolean
        Get
            Return _pending.IsAddingCompleted
        End Get
    End Property

    ''' <summary>正常に動いている秒数（まだ映像が流れていない時や、書き込みが滞っている時は 0）</summary>
    Public ReadOnly Property RunningSeconds As Double
        Get
            Dim blockedSince As Long = Interlocked.Read(_writeStarted)
            If Not Started OrElse (blockedSince <> 0 AndAlso Environment.TickCount64 - blockedSince > 1000) Then Return 0
            Return (DateTime.Now - _runner.StartedAt).TotalSeconds
        End Get
    End Property

    Public Sub Offer(data As Byte())
        If _overflowed OrElse _pending.IsAddingCompleted OrElse Not _runner.IsAlive Then Return
        If Interlocked.Add(_pendingBytes, data.Length) > MAX_PENDING_BYTES Then
            _runner.AddError("出力先への書き込みが追いつかないため停止しました")
            _overflowed = True
            Task.Run(AddressOf _runner.Kill) ' 終了待ちで、もう片方の出力を止めないようにする
            Return
        End If
        _pending.Add(data)
    End Sub

    Public Sub CompleteInput()
        _pending.CompleteAdding()
    End Sub

    Private Sub WriteLoop()
        For Each nal In _pending.GetConsumingEnumerable()
            Interlocked.Add(_pendingBytes, -nal.Length)
            Interlocked.Exchange(_writeStarted, Environment.TickCount64)
            If Not _runner.Write(nal, nal.Length, _writeTimeoutMs) Then Return
            Interlocked.Exchange(_writeStarted, 0)
        Next
    End Sub

    ''' <summary>残りを書き終えてから、FFmpeg を自然終了させる</summary>
    Public Sub Close(timeoutMs As Integer)
        _source.Remove(Me)
        CompleteInput()
        If Not _writer.Wait(timeoutMs) Then _runner.Kill()
        _runner.StopGracefully(timeoutMs)
        _runner.Release()
    End Sub
End Class

''' <summary>
''' 録画・配信それぞれの起動・停止・再試行を管理する。
''' 時間のかかる処理は別スレッドで行い、映像の流れを止めない。
''' </summary>
Friend Class OutputBranch
    Private Const HEALTHY_SEC As Double = 5
    Private Const RETRY_SEC As Double = 5
    Private Const CLOSE_TIMEOUT_MS As Integer = 8000

    Private ReadOnly _create As Func(Of H264Broadcaster, OutputSession)
    Private ReadOnly _report As Action(Of ClsZwoCamera.OutputState, String)

    Private _task As Task = Nothing
    Private _starting As Boolean = False
    Private _session As OutputSession = Nothing
    Private _startError As String = ""
    Private _key As String = ""
    Private _source As H264Broadcaster = Nothing
    Private _nextStart As DateTime = DateTime.MinValue

    Public Sub New(create As Func(Of H264Broadcaster, OutputSession), report As Action(Of ClsZwoCamera.OutputState, String))
        _create = create
        _report = report
    End Sub

    ''' <summary>
    ''' 定期的に呼び、あるべき状態に近づける。
    ''' source が Nothing なら出力しない。key（保存先・URL等）が変わると起動し直す。
    ''' </summary>
    Public Sub Poll(source As H264Broadcaster, key As String)
        If _task IsNot Nothing Then
            If Not _task.IsCompleted Then Return
            _task = Nothing
            If _starting Then
                _starting = False
                If _session Is Nothing Then
                    _nextStart = DateTime.Now.AddSeconds(RETRY_SEC)
                    If source IsNot Nothing Then _report(ClsZwoCamera.OutputState.Failed, _startError)
                End If
            End If
        End If

        If _session IsNot Nothing Then
            If source IsNot _source OrElse key <> _key OrElse _session.InputCompleted Then
                _nextStart = DateTime.MinValue
                BeginClose()
            ElseIf Not _session.IsAlive Then
                _report(ClsZwoCamera.OutputState.Failed, _session.LastError)
                _nextStart = DateTime.Now.AddSeconds(RETRY_SEC)
                BeginClose()
            ElseIf _session.RunningSeconds >= HEALTHY_SEC Then
                _report(ClsZwoCamera.OutputState.Running, "")
            End If
        ElseIf source IsNot Nothing AndAlso (DateTime.Now >= _nextStart OrElse key <> _key) Then
            _source = source
            _key = key
            _starting = True
            _task = Task.Run(
                Sub()
                    Try
                        _session = _create(source)
                    Catch ex As Exception
                        _startError = ex.Message
                    End Try
                End Sub)
        End If
    End Sub

    Private Sub BeginClose()
        Dim closing As OutputSession = _session
        _session = Nothing
        _task = Task.Run(Sub() closing.Close(CLOSE_TIMEOUT_MS))
    End Sub

    ''' <summary>終了処理。録画ファイルが閉じられるまで待つ。</summary>
    Public Sub Shutdown()
        If _task IsNot Nothing Then _task.Wait()
        If _session IsNot Nothing Then _session.Close(CLOSE_TIMEOUT_MS)
        _session = Nothing
    End Sub
End Class