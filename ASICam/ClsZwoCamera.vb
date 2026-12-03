Imports System.Runtime.InteropServices
Imports System.Threading
Imports System.Threading.Tasks
Imports OpenCvSharp

Public Class ClsZwoCamera
    Implements ICameraProvider

    Public Event FrameArrived(ByVal frame As Mat) Implements ICameraProvider.FrameArrived

    ' 💡【追加】容量不足の緊急停止を通知するイベント
    Public Event DiskSpaceCritical()

    ' 💡【修正版で追加】カメラから映像が一定時間届かない（True）／復帰した（False）ことを通知するイベント
    Public Event CaptureStalled(ByVal isStalled As Boolean)

    ' 💡【修正版で追加】ハードウェアエンコーダが使えずソフトウェアに切り替えたことを通知するイベント
    Public Event EncoderFallback(ByVal reason As String)

    ' ==========================================================
    ' 💡【修正版で追加】動作パラメータ
    ' ==========================================================
    ' FFmpeg に「入力終了」を伝えてから、自然終了（MP4の書き終わり）を待つ最大時間
    Private Const FFMPEG_STOP_TIMEOUT_MS As Integer = 8000
    ' 出力ループ全体の停止を待つ最大時間（配信＋録画の2プロセス分＋余裕）
    Private Const OUTPUT_STOP_TIMEOUT_MS As Integer = 20000
    ' FFmpeg が落ちた後、再起動するまでの待ち時間（毎フレーム再起動の暴走を防ぐ）
    Private Const FFMPEG_RESTART_BACKOFF_SEC As Integer = 5
    ' 古いファイルの削除間隔 / 空き容量チェック間隔
    Private Const CLEANUP_INTERVAL_MIN As Integer = 60
    Private Const DISK_CHECK_INTERVAL_MIN As Integer = 5
    Private Const DISK_CRITICAL_GB As Double = 10.0
    ' 映像が届かない状態がこの時間（最低値）を超えたら「停止」とみなす
    Private Const CAPTURE_STALL_MIN_MS As Integer = 10000
    ' 停止中に SDK のキャプチャ再開を試みる間隔
    Private Const CAPTURE_RECOVERY_INTERVAL_SEC As Integer = 30
    ' 録画ファイル名の接頭辞（自動削除はこの名前のファイルだけを対象にする）
    Public Const RECORD_FILE_PREFIX As String = "ASICam_"
    ' True: 断片化MP4で保存する（停電・強制終了でも途中までのファイルが再生できる）
    Private Const USE_FRAGMENTED_MP4 As Boolean = True

    ' --- クラス内部の変数 ---
    Private _cameraId As Integer = -1
    Private _camWidth As Integer
    Private _camHeight As Integer
    Private _bufferSize As Integer
    Private _bufferPtr As IntPtr = IntPtr.Zero
    Private _isCapturing As Boolean = False
    Private _captureTask As Task = Nothing

    Private _currentFlipMode As Integer = 0
    Private _isColorCam As Boolean = False
    Private _bayerCode As ColorConversionCodes = ColorConversionCodes.BayerBG2BGR

    ' ★現在のビニング値を記憶する変数
    Private _currentBin As Integer = 1

    ' ★出力ループ制作用変数（配信・録画共通）
    Private _isOutputRunning As Boolean = False
    Private _outputTask As Task = Nothing
    Private _streamQueue As New System.Collections.Concurrent.ConcurrentQueue(Of Mat)()

    ' 💡 配信・録画の独立状態を記憶する変数
    Private _isStreamEnabled As Boolean = False
    Private _streamUrl As String = ""
    Private _isRecordEnabled As Boolean = False
    Private _recordSavePath As String = ""
    Private _retentionDays As Integer = 7 ' 💡【追加】保存日数を記憶
    ' 💡【修正】分割時間もフィールドで保持（出力ループ起動時の値に固定されないように）
    Private _splitMinutes As Integer = 10

    ' 💡【修正版で追加】HWエンコーダが実行時に失敗した場合、ソフトウェアに切り替えるフラグ
    Private _forceSoftwareEncoder As Boolean = False

    ' 💡【修正版で追加】お掃除・容量チェックが重複して走らないようにするフラグ（0=空き, 1=実行中）
    Private _housekeepingBusy As Integer = 0

    ' ★カメラの実際のFPSをリアルタイムに追跡する変数
    Private _currentFps As Double = 30.0

    ' --- プロパティ ---
    Public ReadOnly Property Width As Integer
        Get
            Return _camWidth
        End Get
    End Property

    Public ReadOnly Property Height As Integer
        Get
            Return _camHeight
        End Get
    End Property

    Public ReadOnly Property IsRunning As Boolean
        Get
            Return _isCapturing
        End Get
    End Property

    Public ReadOnly Property IsColor As Boolean
        Get
            Return _isColorCam
        End Get
    End Property

    Public ReadOnly Property CurrentBin As Integer
        Get
            Return _currentBin
        End Get
    End Property

    Private ReadOnly Property ICameraProvider_IsRunning As Boolean Implements ICameraProvider.IsRunning
        Get
            Return IsRunning
        End Get
    End Property

    Public Property FlipModeSetting As Integer
        Get
            Return _currentFlipMode
        End Get
        Set(value As Integer)
            _currentFlipMode = value
        End Set
    End Property

    Public ReadOnly Property CurrentFps As Double
        Get
            Return _currentFps
        End Get
    End Property


    ' ==========================================================
    ' 💡【修正】カメラ情報は「ID」で取得する
    ' （ASIGetCameraProperty の第2引数はインデックスなので、複数台接続時に別カメラの情報を読んでしまう）
    ' ==========================================================
    Private Function TryGetInfoById(cameraId As Integer, ByRef info As ASI_SDK.ASI_CAMERA_INFO) As Boolean
        info = New ASI_SDK.ASI_CAMERA_INFO()
        Return ASI_SDK.ASIGetCameraPropertyByID(cameraId, info) = 0
    End Function

    ' ==========================================================
    ' 接続と初期化
    ' ==========================================================
    Public Function Connect(cameraId As Integer) As Boolean
        If ASI_SDK.ASIOpenCamera(cameraId) <> 0 Then Return False

        ' 💡【修正】Open 後に失敗した場合は必ず Close してから戻る（カメラが開きっぱなしになるのを防止）
        If ASI_SDK.ASIInitCamera(cameraId) <> 0 Then
            ASI_SDK.ASICloseCamera(cameraId)
            Return False
        End If

        Dim info As ASI_SDK.ASI_CAMERA_INFO = Nothing
        If Not TryGetInfoById(cameraId, info) Then
            ASI_SDK.ASICloseCamera(cameraId)
            Return False
        End If

        _cameraId = cameraId
        _camWidth = info.MaxWidth
        _camHeight = info.MaxHeight
        _isColorCam = (info.IsColorCam = 1)
        _currentBin = 1

        If _isColorCam Then
            Select Case info.BayerPattern
                Case 0 : _bayerCode = ColorConversionCodes.BayerBG2BGR
                Case 1 : _bayerCode = ColorConversionCodes.BayerRG2BGR
                Case 2 : _bayerCode = ColorConversionCodes.BayerGB2BGR
                Case 3 : _bayerCode = ColorConversionCodes.BayerGR2BGR
            End Select
        End If

        If ASI_SDK.ASISetROIFormat(_cameraId, _camWidth, _camHeight, _currentBin, ASI_SDK.ASI_IMG_TYPE.ASI_IMG_RAW8) <> 0 Then
            ASI_SDK.ASICloseCamera(_cameraId)
            _cameraId = -1
            Return False
        End If

        AllocateBuffer(_camWidth, _camHeight)

        Return True
    End Function

    Public Function SetBinning(bin As Integer) As Boolean
        If _cameraId = -1 Then Return False
        Dim info As ASI_SDK.ASI_CAMERA_INFO = Nothing
        If Not TryGetInfoById(_cameraId, info) Then Return False
        Return ApplyFormat(bin, info.MaxWidth \ bin, info.MaxHeight \ bin)
    End Function

    Public Function SetROI(w As Integer, h As Integer) As Boolean
        If _cameraId = -1 Then Return False
        Return ApplyFormat(_currentBin, w, h)
    End Function

    Public Function ApplyFormat(bin As Integer, w As Integer, h As Integer) As Boolean
        If _cameraId = -1 Then Return False

        Dim info As ASI_SDK.ASI_CAMERA_INFO = Nothing
        If Not TryGetInfoById(_cameraId, info) Then Return False

        Dim wasCapturing As Boolean = _isCapturing
        If wasCapturing Then StopCamera()

        Dim currentMaxW As Integer = info.MaxWidth \ bin
        Dim currentMaxH As Integer = info.MaxHeight \ bin

        Dim startX As Integer = ((currentMaxW - w) \ 2 \ 4) * 4
        Dim startY As Integer = ((currentMaxH - h) \ 2 \ 2) * 2

        ASI_SDK.ASISetStartPos(_cameraId, 0, 0)
        Dim res = ASI_SDK.ASISetROIFormat(_cameraId, w, h, bin, ASI_SDK.ASI_IMG_TYPE.ASI_IMG_RAW8)

        If res = 0 Then
            ASI_SDK.ASISetStartPos(_cameraId, startX, startY)
            _currentBin = bin
            _camWidth = w
            _camHeight = h
            AllocateBuffer(_camWidth, _camHeight)
            If wasCapturing Then StartCamera(_cameraId)
            Return True
        End If

        If wasCapturing AndAlso Not _isCapturing Then StartCamera(_cameraId)
        Return False
    End Function

    Private Sub AllocateBuffer(w As Integer, h As Integer)
        If _bufferPtr <> IntPtr.Zero Then
            Marshal.FreeHGlobal(_bufferPtr)
            _bufferPtr = IntPtr.Zero
        End If
        _bufferSize = w * h
        _bufferPtr = Marshal.AllocHGlobal(_bufferSize)
    End Sub

    ' ==========================================================
    ' FFmpeg 出力制御メソッド（RTSP配信 ＆ ローカル録画を統合制御）
    ' ==========================================================
    Public Sub UpdateOutputState(isStream As Boolean, url As String, isRecord As Boolean, savePath As String, retentionDays As Integer, splitMinutes As Integer)
        ' 💡【修正】すべてフィールドに保存し、出力ループは毎回ここから最新値を読む
        '   （以前は URL と分割時間がループ起動時の値に固定されていた）
        _streamUrl = url
        _recordSavePath = savePath
        _retentionDays = retentionDays
        _splitMinutes = If(splitMinutes > 0, splitMinutes, 10)
        _isStreamEnabled = isStream
        _isRecordEnabled = isRecord

        ' 設定が操作されたら、HWエンコーダをもう一度試せるようにする
        _forceSoftwareEncoder = False

        ' 💡 配信または録画の「どちらか片方でもON」なら、裏方のFFmpeg出力ループを動かす
        Dim shouldOutput As Boolean = _isStreamEnabled OrElse _isRecordEnabled

        If shouldOutput Then
            If Not _isOutputRunning Then
                ' 💡【修正】前回のループがまだ終了処理中なら、終わるのを待ってから起動（二重起動防止）
                WaitOutputTask()

                _isOutputRunning = True
                ' キューの大掃除
                DrainQueue()

                _outputTask = Task.Run(AddressOf StreamLoopWorker)
            End If
        Else
            ' 両方OFFなら、裏方のFFmpegを完全に停止する
            StopStreaming()
        End If
    End Sub

    Public Sub StopStreaming()
        _isOutputRunning = False
        WaitOutputTask()
        DrainQueue()
    End Sub

    Private Sub WaitOutputTask()
        If _outputTask Is Nothing Then Return
        Try
            If _outputTask.Wait(OUTPUT_STOP_TIMEOUT_MS) Then
                _outputTask = Nothing
            End If
        Catch ex As Exception
            ' タスク内で例外が出ていた場合も終了扱い
            _outputTask = Nothing
        End Try
    End Sub

    Private Sub DrainQueue()
        Dim dummy As Mat = Nothing
        While _streamQueue.TryDequeue(dummy)
            If dummy IsNot Nothing Then dummy.Dispose()
        End While
    End Sub

    ' ==========================================================
    ' 撮影の開始・停止
    ' ==========================================================
    Public Function StartCamera(deviceIndex As Integer) As Boolean Implements ICameraProvider.StartCamera
        If _cameraId < 0 Then Return False
        If ASI_SDK.ASIStartVideoCapture(_cameraId) = 0 Then
            _isCapturing = True
            _captureTask = Task.Run(AddressOf CaptureLoopWorker)
            Return True
        End If
        Return False
    End Function

    Public Sub StopCamera() Implements ICameraProvider.StopCamera
        If _cameraId >= 0 AndAlso _isCapturing Then
            _isCapturing = False
            If _captureTask IsNot Nothing Then
                Try
                    _captureTask.Wait(12000)
                Catch ex As Exception
                End Try
                _captureTask = Nothing
            End If
            ASI_SDK.ASIStopVideoCapture(_cameraId)
        End If
    End Sub

    ' ==========================================================
    ' 映像取得ループ ＆ タイムスタンプ ＆ キュー投入
    ' ==========================================================
    Private Sub CaptureLoopWorker()
        Dim val As Integer = 0
        Dim isAuto As Integer = 0
        Dim waitMs As Integer = 1000

        Dim measuredFrameCount As Integer = 0
        Dim lastFpsTime As DateTime = DateTime.Now

        ' 💡【修正版で追加】映像停止の検知用
        Dim lastFrameTime As DateTime = DateTime.Now
        Dim lastRecoveryTime As DateTime = DateTime.Now
        Dim isStalled As Boolean = False

        While _isCapturing
            ' 💡【修正】ループ全体を Try で保護。
            '   以前は1回の例外（OpenCV、イベントハンドラ等）でタスクが静かに終了し、
            '   画面は「録画中」のまま映像だけ止まる状態になっていた。
            Try
                If _bufferPtr = IntPtr.Zero Then
                    Thread.Sleep(10)
                    Continue While
                End If

                If ASI_SDK.ASIGetControlValue(_cameraId, ASI_SDK.ASI_CONTROL_TYPE.ASI_EXPOSURE, val, isAuto) = 0 Then
                    waitMs = CInt((val / 1000) * 2 + 500)
                End If

                Dim status = ASI_SDK.ASIGetVideoData(_cameraId, _bufferPtr, _bufferSize, waitMs)

                If status = 0 Then
                    If Not _isCapturing Then Exit While

                    lastFrameTime = DateTime.Now
                    If isStalled Then
                        isStalled = False
                        SafeRaiseCaptureStalled(False)
                    End If

                    measuredFrameCount += 1
                    Dim elapsed As Double = (DateTime.Now - lastFpsTime).TotalSeconds

                    If elapsed >= 1.0 Then
                        Dim realFps As Double = measuredFrameCount / elapsed
                        If realFps > 30.0 Then realFps = 30.0
                        If realFps < 0.5 Then realFps = 0.5

                        _currentFps = realFps
                        measuredFrameCount = 0
                        lastFpsTime = DateTime.Now
                    End If

                    Using rawMat As Mat = Mat.FromPixelData(_camHeight, _camWidth, MatType.CV_8UC1, _bufferPtr)
                        Using outFrame As New Mat()

                            If _isColorCam Then
                                Cv2.CvtColor(rawMat, outFrame, _bayerCode)
                            Else
                                Cv2.CvtColor(rawMat, outFrame, ColorConversionCodes.GRAY2BGR)
                            End If

                            ' 反転処理
                            Dim flipVal As Integer = _currentFlipMode
                            If flipVal = 1 Then
                                Cv2.Flip(outFrame, outFrame, FlipMode.Y)
                            ElseIf flipVal = 2 Then
                                Cv2.Flip(outFrame, outFrame, FlipMode.X)
                            ElseIf flipVal = 3 Then
                                Cv2.Flip(outFrame, outFrame, FlipMode.XY)
                            End If

                            ' ==========================================================
                            ' 💡【自動リサイズ版】カメラの解像度に合わせて文字サイズを最適化
                            ' ==========================================================
                            Dim timeStr As String = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")

                            Dim fontScale As Double = Math.Max(0.5, outFrame.Height / 700.0)
                            Dim thickness As Integer = CInt(Math.Max(1, fontScale * 2.0))

                            Dim outlineThickness As Integer = thickness + CInt(Math.Max(2, fontScale * 1.5))
                            Dim margin As Integer = CInt(Math.Max(10, 12 * fontScale))

                            Dim baseLine As Integer = 0
                            Dim textSize As Size = Cv2.GetTextSize(timeStr, HersheyFonts.HersheySimplex, fontScale, thickness, baseLine)

                            Dim textX As Integer = outFrame.Width - textSize.Width - margin
                            Dim textY As Integer = outFrame.Height - margin
                            Dim textOrg As New Point(textX, textY)

                            Cv2.PutText(outFrame, timeStr, textOrg, HersheyFonts.HersheySimplex, fontScale, Scalar.Black, outlineThickness, LineTypes.AntiAlias)
                            Cv2.PutText(outFrame, timeStr, textOrg, HersheyFonts.HersheySimplex, fontScale, Scalar.White, thickness, LineTypes.AntiAlias)
                            ' ==========================================================

                            ' 💡 配信か録画のどちらかが動いていればキューに投入
                            If _isOutputRunning Then
                                While _streamQueue.Count >= 60
                                    Dim discarded As Mat = Nothing
                                    If _streamQueue.TryDequeue(discarded) Then
                                        If discarded IsNot Nothing Then discarded.Dispose()
                                    End If
                                End While
                                _streamQueue.Enqueue(outFrame.Clone())
                            End If

                            ' 💡【修正】イベントハンドラ（UI側）の例外で撮影ループが止まらないよう個別に保護
                            Dim previewFrame As Mat = outFrame.Clone()
                            Try
                                RaiseEvent FrameArrived(previewFrame)
                            Catch ex As Exception
                                System.Diagnostics.Debug.WriteLine("FrameArrived ハンドラ例外: " & ex.Message)
                                If Not previewFrame.IsDisposed Then previewFrame.Dispose()
                            End Try

                        End Using
                    End Using
                Else
                    ' 💡【修正版で追加】映像が一定時間届かなければ「停止」を通知し、キャプチャ再開を試みる
                    Dim stallLimitMs As Integer = Math.Max(CAPTURE_STALL_MIN_MS, waitMs * 3)
                    If (DateTime.Now - lastFrameTime).TotalMilliseconds > stallLimitMs Then
                        If Not isStalled Then
                            isStalled = True
                            SafeRaiseCaptureStalled(True)
                        End If

                        If (DateTime.Now - lastRecoveryTime).TotalSeconds >= CAPTURE_RECOVERY_INTERVAL_SEC Then
                            lastRecoveryTime = DateTime.Now
                            System.Diagnostics.Debug.WriteLine("映像停止を検知。キャプチャの再開を試みます。")
                            ASI_SDK.ASIStopVideoCapture(_cameraId)
                            ASI_SDK.ASIStartVideoCapture(_cameraId)
                        End If
                    End If
                    Thread.Sleep(10)
                End If

            Catch ex As Exception
                System.Diagnostics.Debug.WriteLine("CaptureLoopWorker 例外: " & ex.Message)
                Thread.Sleep(100)
            End Try
        End While
    End Sub

    Private Sub SafeRaiseCaptureStalled(isStalled As Boolean)
        Try
            RaiseEvent CaptureStalled(isStalled)
        Catch ex As Exception
        End Try
    End Sub

    ' ==========================================================
    ' 💡【修正版で追加】FFmpeg プロセスを1本管理する小さな部品
    '   ・stderr を読み取り、エラー内容を保持する（エンコーダ失敗の判定に使う）
    '   ・停止時は「入力を閉じて自然終了を待つ」→ 時間切れの時だけ Kill
    ' ==========================================================
    Private Class FfmpegRunner
        Private _proc As System.Diagnostics.Process
        Private ReadOnly _errLock As New Object()
        Private ReadOnly _errLines As New List(Of String)()

        Public ReadOnly Property Name As String
        Public ReadOnly Property IsHardware As Boolean

        Private Sub New(name As String, proc As System.Diagnostics.Process, isHardware As Boolean)
            Me.Name = name
            _proc = proc
            Me.IsHardware = isHardware
        End Sub

        Public Shared Function Start(name As String, exePath As String, args As String, isHardware As Boolean) As FfmpegRunner
            Dim startInfo As New System.Diagnostics.ProcessStartInfo()
            startInfo.FileName = exePath
            startInfo.Arguments = args
            startInfo.UseShellExecute = False
            startInfo.RedirectStandardInput = True
            startInfo.RedirectStandardError = True
            startInfo.CreateNoWindow = True

            Dim p As New System.Diagnostics.Process()
            p.StartInfo = startInfo
            Dim runner As New FfmpegRunner(name, p, isHardware)
            AddHandler p.ErrorDataReceived, AddressOf runner.OnErrorData

            Try
                p.Start()
                p.BeginErrorReadLine()
                Return runner
            Catch ex As Exception
                System.Diagnostics.Debug.WriteLine($"{name}FFmpeg起動失敗: {ex.Message}")
                Try : p.Dispose() : Catch : End Try
                Return Nothing
            End Try
        End Function

        Private Sub OnErrorData(sender As Object, e As System.Diagnostics.DataReceivedEventArgs)
            If String.IsNullOrWhiteSpace(e.Data) Then Return
            SyncLock _errLock
                _errLines.Add(e.Data)
                If _errLines.Count > 20 Then _errLines.RemoveAt(0)
            End SyncLock
            System.Diagnostics.Debug.WriteLine($"[ffmpeg {Name}] {e.Data}")
        End Sub

        Public ReadOnly Property LastError As String
            Get
                SyncLock _errLock
                    Return String.Join(" / ", _errLines)
                End SyncLock
            End Get
        End Property

        Public ReadOnly Property IsAlive As Boolean
            Get
                Try
                    Return _proc IsNot Nothing AndAlso Not _proc.HasExited
                Catch ex As Exception
                    Return False
                End Try
            End Get
        End Property

        ''' <summary>エラー出力から「エンコーダが開けなかった」と判断できるか</summary>
        Public Function LooksLikeEncoderFailure() As Boolean
            Dim msg As String = LastError.ToLowerInvariant()
            ' ※ 保存先パス等に偶然含まれにくい語だけで判定する
            Return msg.Contains("encoder") OrElse msg.Contains("nvenc") OrElse msg.Contains("h264_qsv") OrElse
                   msg.Contains("h264_amf") OrElse msg.Contains("amfrt") OrElse msg.Contains("mfx") OrElse
                   msg.Contains("nvcuda")
        End Function

        Public Function Write(buffer As Byte(), size As Integer) As Boolean
            Try
                If Not IsAlive Then Return False
                _proc.StandardInput.BaseStream.Write(buffer, 0, size)
                _proc.StandardInput.BaseStream.Flush()
                Return True
            Catch ex As Exception
                System.Diagnostics.Debug.WriteLine($"FFmpeg Pipe Write Error ({Name}): {ex.Message}")
                Return False
            End Try
        End Function

        ''' <summary>
        ''' 入力パイプを閉じて FFmpeg に自然終了させる（MP4 の末尾情報がきちんと書き込まれる）。
        ''' timeoutMs 以内に終わらなかった場合だけ強制終了する。
        ''' </summary>
        Public Sub StopGracefully(timeoutMs As Integer)
            If _proc Is Nothing Then Return
            Try
                If Not _proc.HasExited Then
                    Try : _proc.StandardInput.Close() : Catch : End Try
                    If Not _proc.WaitForExit(timeoutMs) Then
                        System.Diagnostics.Debug.WriteLine($"FFmpeg ({Name}) が時間内に終了しないため強制終了します")
                        _proc.Kill()
                        _proc.WaitForExit(2000)
                    End If
                End If
            Catch ex As Exception
            Finally
                Try : _proc.Dispose() : Catch : End Try
                _proc = Nothing
            End Try
        End Sub
    End Class

    ' ==========================================================
    ' ★ 2プロセス並行ランナー方式：FFmpeg出力ループ
    ' ==========================================================
    Private Sub StreamLoopWorker()
        Dim streamRunner As FfmpegRunner = Nothing
        Dim recordRunner As FfmpegRunner = Nothing

        ' 💡【修正】FFmpeg が落ちた時の再起動予定時刻（バックオフ）
        Dim nextStreamStart As DateTime = DateTime.MinValue
        Dim nextRecordStart As DateTime = DateTime.MinValue

        Dim lastW As Integer = 0
        Dim lastH As Integer = 0

        ' 前回の配信・録画状態を記憶
        Dim lastStreamState As Boolean = False
        Dim lastRecordState As Boolean = False
        Dim lastUrl As String = ""
        Dim lastSavePath As String = ""
        Dim lastSplit As Integer = 0
        Dim lastEncoderPref As Integer = -1

        Dim videoBuffer() As Byte = Nothing

        Dim lastCleanupTime As DateTime = DateTime.MinValue ' 初回はすぐに実行
        Dim lastDiskCheckTime As DateTime = DateTime.MinValue

        Dim exePath As String = System.IO.Path.Combine(Application.StartupPath, "ffmpeg.exe")

        ' 💡【修正】実際のFPS変動に惑わされないよう、配信のベースFPSを30固定にする
        Dim fpsStr As String = "30.0"
        Dim gopSize As Integer = 30

        ' 💡【修正版で追加】FFmpeg のログはエラーだけを出す（stderr を読み取ってエラー判定に使う）
        Dim inputArgsHead As String = "-hide_banner -nostats -loglevel error -y -use_wallclock_as_timestamps 1 -f rawvideo -vcodec rawvideo -pix_fmt bgr24 "

        While _isOutputRunning
            Try
                ' ==========================================================
                ' 💡 自動お掃除（1時間ごと）と 空き容量チェック（5分ごと）
                '    どちらも別スレッドで実行し、映像パイプラインを止めない
                ' ==========================================================
                If _isRecordEnabled Then
                    Dim doCleanup As Boolean = (DateTime.Now - lastCleanupTime).TotalMinutes >= CLEANUP_INTERVAL_MIN
                    Dim doDiskCheck As Boolean = (DateTime.Now - lastDiskCheckTime).TotalMinutes >= DISK_CHECK_INTERVAL_MIN
                    If (doCleanup OrElse doDiskCheck) AndAlso Interlocked.CompareExchange(_housekeepingBusy, 1, 0) = 0 Then
                        If doCleanup Then lastCleanupTime = DateTime.Now
                        If doDiskCheck Then lastDiskCheckTime = DateTime.Now
                        Dim hkPath As String = _recordSavePath
                        Dim hkDays As Integer = _retentionDays
                        Dim hkCleanup As Boolean = doCleanup
                        Task.Run(Sub() RunHousekeeping(hkPath, hkDays, hkCleanup))
                    End If
                End If

                ' ==========================================================
                ' 💡 キューからのフレーム取り出し
                ' ==========================================================
                Dim frame As Mat = Nothing
                If Not _streamQueue.TryDequeue(frame) Then
                    Thread.Sleep(10)
                    Continue While
                End If

                Using frame
                    ' 今回のループで使う設定値をまとめて読み出す
                    Dim curStream As Boolean = _isStreamEnabled
                    Dim curRecord As Boolean = _isRecordEnabled
                    Dim curUrl As String = _streamUrl
                    Dim curSavePath As String = _recordSavePath
                    Dim curSplit As Integer = _splitMinutes
                    Dim curEncoderPref As Integer = My.Settings.EncoderPreference

                    ' 1. 解像度・ON/OFF・URL・保存先・分割時間・エンコーダ設定のいずれかが変わったか？
                    Dim baseChanged As Boolean =
                        lastW <> frame.Width OrElse lastH <> frame.Height OrElse
                        lastStreamState <> curStream OrElse lastRecordState <> curRecord OrElse
                        (curStream AndAlso lastUrl <> curUrl) OrElse
                        (curRecord AndAlso (lastSavePath <> curSavePath OrElse lastSplit <> curSplit)) OrElse
                        lastEncoderPref <> curEncoderPref

                    If baseChanged Then
                        ' 💡【修正】Kill ではなく、入力を閉じて自然終了を待つ（録画中ファイルが壊れない）
                        If streamRunner IsNot Nothing Then streamRunner.StopGracefully(FFMPEG_STOP_TIMEOUT_MS) : streamRunner = Nothing
                        If recordRunner IsNot Nothing Then recordRunner.StopGracefully(FFMPEG_STOP_TIMEOUT_MS) : recordRunner = Nothing

                        ' 停止を待っている間に溜まった古いフレームは捨てる
                        If lastW > 0 Then DrainQueue()

                        ' 共用バッファの確保
                        ReDim videoBuffer(frame.Width * frame.Height * 3 - 1)

                        ' 状態の同期
                        lastW = frame.Width
                        lastH = frame.Height
                        lastStreamState = curStream
                        lastRecordState = curRecord
                        lastUrl = curUrl
                        lastSavePath = curSavePath
                        lastSplit = curSplit
                        lastEncoderPref = curEncoderPref
                        nextStreamStart = DateTime.MinValue
                        nextRecordStart = DateTime.MinValue
                    End If

                    ' ==========================================================
                    ' 2. RTSP配信プロセスの監視・起動
                    ' ==========================================================
                    If curStream Then
                        If streamRunner IsNot Nothing AndAlso Not streamRunner.IsAlive Then
                            HandleRunnerDied(streamRunner)
                            streamRunner.StopGracefully(0)
                            streamRunner = Nothing
                            nextStreamStart = DateTime.Now.AddSeconds(FFMPEG_RESTART_BACKOFF_SEC)
                        End If

                        If streamRunner Is Nothing AndAlso DateTime.Now >= nextStreamStart Then
                            Dim encArgs As String = BasFunction.GetEncoderArgsFor(fpsStr, gopSize, lastW, lastH, _forceSoftwareEncoder)
                            Dim streamArgs As String = inputArgsHead & $"-s {lastW}x{lastH} -i - " &
                                encArgs &
                                $"-rtsp_transport tcp -f rtsp {curUrl}"

                            streamRunner = FfmpegRunner.Start("配信", exePath, streamArgs, BasFunction.IsHardwareEncoderArgs(encArgs))
                            If streamRunner Is Nothing Then nextStreamStart = DateTime.Now.AddSeconds(FFMPEG_RESTART_BACKOFF_SEC)
                        End If
                    End If

                    ' ==========================================================
                    ' 3. ローカル録画プロセスの監視・起動（時計連動）
                    ' ==========================================================
                    If curRecord Then
                        If recordRunner IsNot Nothing AndAlso Not recordRunner.IsAlive Then
                            HandleRunnerDied(recordRunner)
                            recordRunner.StopGracefully(0)
                            recordRunner = Nothing
                            nextRecordStart = DateTime.Now.AddSeconds(FFMPEG_RESTART_BACKOFF_SEC)
                        End If

                        If recordRunner Is Nothing AndAlso DateTime.Now >= nextRecordStart Then
                            Dim normalPath As String = curSavePath.Replace("\", "/")
                            If Not System.IO.Directory.Exists(curSavePath) Then System.IO.Directory.CreateDirectory(curSavePath)

                            Dim splitSeconds As Integer = curSplit * 60

                            ' 💡【修正】断片化MP4: 停電や強制終了でも、途中までの録画が再生できる
                            Dim mp4Opts As String = ""
                            If USE_FRAGMENTED_MP4 Then
                                mp4Opts = "-segment_format_options movflags=+frag_keyframe+empty_moov+default_base_moof "
                            End If

                            Dim encArgs As String = BasFunction.GetEncoderArgsFor(fpsStr, gopSize, lastW, lastH, _forceSoftwareEncoder)
                            Dim recordArgs As String = inputArgsHead & $"-s {lastW}x{lastH} -i - " &
                                encArgs &
                                $"-f segment -segment_format mp4 {mp4Opts}-segment_time {splitSeconds} -segment_atclocktime 1 -reset_timestamps 1 -strftime 1 ""{normalPath}/{RECORD_FILE_PREFIX}%Y%m%d_%H%M00.mp4"""

                            recordRunner = FfmpegRunner.Start("録画", exePath, recordArgs, BasFunction.IsHardwareEncoderArgs(encArgs))
                            If recordRunner Is Nothing Then nextRecordStart = DateTime.Now.AddSeconds(FFMPEG_RESTART_BACKOFF_SEC)
                        End If
                    End If

                    ' ==========================================================
                    ' 4. 生画像データをそれぞれに送信
                    ' ==========================================================
                    If streamRunner IsNot Nothing OrElse recordRunner IsNot Nothing Then
                        Dim size As Integer = frame.Width * frame.Height * 3
                        Marshal.Copy(frame.Data, videoBuffer, 0, size)

                        If streamRunner IsNot Nothing Then streamRunner.Write(videoBuffer, size)
                        If recordRunner IsNot Nothing Then recordRunner.Write(videoBuffer, size)
                    End If
                End Using

            Catch ex As Exception
                System.Diagnostics.Debug.WriteLine("StreamLoopWorker 例外: " & ex.Message)
                Thread.Sleep(100)
            End Try
        End While

        ' ==========================================================
        ' ループ終了時のお片付け処理（自然終了を待つ）
        ' ==========================================================
        If streamRunner IsNot Nothing Then streamRunner.StopGracefully(FFMPEG_STOP_TIMEOUT_MS)
        If recordRunner IsNot Nothing Then recordRunner.StopGracefully(FFMPEG_STOP_TIMEOUT_MS)

        videoBuffer = Nothing
    End Sub

    ''' <summary>
    ''' FFmpeg が予期せず終了した時の処理。
    ''' HWエンコーダの失敗と判断できる場合は、以降ソフトウェアエンコードに切り替える。
    ''' </summary>
    Private Sub HandleRunnerDied(runner As FfmpegRunner)
        Dim err As String = runner.LastError
        System.Diagnostics.Debug.WriteLine($"FFmpeg ({runner.Name}) が終了しました: {err}")

        If runner.IsHardware AndAlso Not _forceSoftwareEncoder AndAlso runner.LooksLikeEncoderFailure() Then
            _forceSoftwareEncoder = True
            Try
                RaiseEvent EncoderFallback(err)
            Catch ex As Exception
            End Try
        End If
    End Sub

    ''' <summary>
    ''' 古い録画の削除と空き容量チェック（別スレッドで実行）
    ''' </summary>
    Private Sub RunHousekeeping(savePath As String, retentionDays As Integer, doCleanup As Boolean)
        Try
            ' --- 🧹 A. 自動お掃除（古いファイルの削除） ---
            ' 💡【修正】削除対象は「このアプリが作った録画ファイル（ASICam_*.mp4）」かつ「保存先フォルダ直下」だけ。
            '   以前は *.mp4 をサブフォルダまで全部対象にしていたため、保存先に「ビデオ」フォルダ等を
            '   選ぶと、録画と無関係な動画まで完全削除される危険があった。
            ' 💡【修正】判定は作成日時ではなく「最終更新日時」（コピー・移動で作成日時が変わるため）
            If doCleanup AndAlso Not String.IsNullOrEmpty(savePath) AndAlso System.IO.Directory.Exists(savePath) Then
                Dim threshold As DateTime = DateTime.Now.AddDays(-retentionDays)
                Dim dirInfo As New System.IO.DirectoryInfo(savePath)

                For Each fileInfo In dirInfo.GetFiles(RECORD_FILE_PREFIX & "*.mp4", System.IO.SearchOption.TopDirectoryOnly)
                    If fileInfo.LastWriteTime < threshold Then
                        Try
                            fileInfo.Delete()
                            System.Diagnostics.Debug.WriteLine($"古い録画を自動削除しました: {fileInfo.Name}")
                        Catch ex As Exception
                            ' 使用中ファイル等は安全スルー
                        End Try
                    End If
                Next
            End If

            ' --- 🚨 B. 空き容量チェック ---
            If Not String.IsNullOrEmpty(savePath) Then
                Dim root As String = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(savePath))
                Dim dInfo As New System.IO.DriveInfo(root)
                If dInfo.IsReady Then
                    Dim freeGB As Double = dInfo.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0)
                    If freeGB < DISK_CRITICAL_GB Then
                        RaiseEvent DiskSpaceCritical()
                    End If
                End If
            End If

        Catch ex As Exception
            System.Diagnostics.Debug.WriteLine("Housekeeping 例外: " & ex.Message)
        Finally
            Interlocked.Exchange(_housekeepingBusy, 0)
        End Try
    End Sub

    Public Sub Disconnect()
        If _cameraId >= 0 Then
            StopStreaming()
            StopCamera()
            ASI_SDK.ASICloseCamera(_cameraId)
            _cameraId = -1

            If _bufferPtr <> IntPtr.Zero Then
                Marshal.FreeHGlobal(_bufferPtr)
                _bufferPtr = IntPtr.Zero
                _bufferSize = 0
            End If
        End If
    End Sub

    Public Function GetSupportedBins(targetID As Integer) As List(Of Integer)
        Dim binList As New List(Of Integer)
        Try
            ' 💡【修正】ID で取得する
            Dim info As ASI_SDK.ASI_CAMERA_INFO = Nothing
            If Not TryGetInfoById(targetID, info) Then Return binList
            For Each b As Integer In info.SupportedBins
                If b = 0 Then Exit For
                binList.Add(b)
            Next
        Catch ex As Exception
        End Try
        Return binList
    End Function

    Protected Overrides Sub Finalize()
        If _bufferPtr <> IntPtr.Zero Then
            Marshal.FreeHGlobal(_bufferPtr)
            _bufferPtr = IntPtr.Zero
        End If
        MyBase.Finalize()
    End Sub

End Class
