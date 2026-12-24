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

    ' 配信・録画が「実際に」動いているかを通知するイベント（detail は失敗時の詳細）
    Public Enum OutputKind
        Stream
        Record
    End Enum
    Public Enum OutputState
        Starting
        Running
        Failed
    End Enum
    Public Event OutputStatusChanged(ByVal kind As OutputKind, ByVal state As OutputState, ByVal detail As String)

    ' USB切断からの復帰でカメラを開き直し、カメラIDが変わったことを通知するイベント
    Public Event CameraIdChanged(ByVal newId As Integer)

    ' ==========================================================
    ' 💡【修正版で追加】動作パラメータ
    ' ==========================================================
    ' FFmpeg に「入力終了」を伝えてから、自然終了（MP4の書き終わり）を待つ最大時間
    Private Const FFMPEG_STOP_TIMEOUT_MS As Integer = 8000
    ' 出力ループ全体の停止を待つ最大時間（エンコード＋録画・配信の終了待ち＋余裕）
    Private Const OUTPUT_STOP_TIMEOUT_MS As Integer = 35000
    ' FFmpeg が落ちた後、再起動するまでの待ち時間（毎フレーム再起動の暴走を防ぐ）
    Private Const FFMPEG_RESTART_BACKOFF_SEC As Integer = 5
    ' 古いファイルの削除間隔 / 空き容量チェック間隔
    Private Const CLEANUP_INTERVAL_MIN As Integer = 60
    Private Const DISK_CHECK_INTERVAL_MIN As Integer = 5
    Private Const DISK_CRITICAL_GB As Double = 10.0
    ' FFmpeg へ渡す前の映像をためる上限（枚数と、合計メモリ量の両方で制限する）
    Private Const QUEUE_MAX_FRAMES As Integer = 60
    Private Const QUEUE_MIN_FRAMES As Integer = 3
    Private Const QUEUE_MAX_BYTES As Long = 512L * 1024 * 1024
    ' 映像が届かない状態がこの時間（最低値）を超えたら「停止」とみなす
    Private Const CAPTURE_STALL_MIN_MS As Integer = 10000
    ' 停止中に SDK のキャプチャ再開を試みる間隔
    Private Const CAPTURE_RECOVERY_INTERVAL_SEC As Integer = 30
    ' 停止を検知してから、最初の復帰を試みるまでの時間（画面側がカメラへの問い合わせを止める猶予）
    Private Const CAPTURE_FIRST_RECOVERY_SEC As Integer = 5
    ' 出力のフレームレート。カメラの実際のFPSが変動しても固定にする（キーフレームは1秒ごと）
    Private Const OUTPUT_FPS As Integer = 30
    Private Const FFMPEG_COMMON_ARGS As String = "-hide_banner -nostats -loglevel error -y"
    ' 録画は、NAS等の一時的な遅れを待てるように長めにする
    Private Const RECORD_WRITE_TIMEOUT_MS As Integer = 30000
    ' FFmpeg が映像をこの時間受け取らなければ「固まった」とみなして止める（配信先が無い時などに起きる）
    Private Const FFMPEG_WRITE_TIMEOUT_MS As Integer = 10000
    ' 録画ファイル名の接頭辞（自動削除はこの名前のファイルだけを対象にする）
    Public Const RECORD_FILE_PREFIX As String = "ASICam_"
    ' True: 断片化MP4で保存する（停電・強制終了でも途中までのファイルが再生できる）
    Private Const USE_FRAGMENTED_MP4 As Boolean = True

    ' --- クラス内部の変数 ---
    Private _cameraId As Integer = -1
    Private _camWidth As Integer
    Private _camHeight As Integer
    Private _startX As Integer = 0
    Private _startY As Integer = 0
    ' 復帰時に「同じカメラ」を探すための情報
    Private _cameraName As String = ""
    Private _cameraSerial As String = ""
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
    Private _encoderPref As Integer = -1

    ' 💡【修正版で追加】お掃除・容量チェックが重複して走らないようにするフラグ（0=空き, 1=実行中）
    Private _housekeepingBusy As Integer = 0

    ' 出力ループへの依頼フラグ（状態の再通知 / FFmpeg の再起動）
    Private _statusResendRequested As Boolean = False
    Private _outputRestartRequested As Boolean = False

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

    ''' <summary>HWエンコーダが使えず、ソフトウェアで動作しているか</summary>
    Public ReadOnly Property IsEncoderFallback As Boolean
        Get
            Return _forceSoftwareEncoder
        End Get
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

        ' 前に接続していたカメラの設定値を、復帰時に送らないようにする
        ASI_SDK.ClearRememberedControls()

        _cameraId = cameraId
        _cameraName = info.Name
        _cameraSerial = ReadSerial(cameraId)
        _startX = 0
        _startY = 0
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
            _startX = startX
            _startY = startY
            _currentBin = bin
            _camWidth = w
            _camHeight = h
            AllocateBuffer(_camWidth, _camHeight)
            If wasCapturing Then RestartCapture()
            Return True
        End If

        If wasCapturing Then RestartCapture()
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

        ' 出力を始める時と、エンコーダ設定が変わった時は、HWエンコーダをもう一度試す
        If Not _isOutputRunning OrElse _encoderPref <> My.Settings.EncoderPreference Then _forceSoftwareEncoder = False
        _encoderPref = My.Settings.EncoderPreference

        ' 画面の表示が「開始中」に戻るので、現在の状態をもう一度通知させる
        _statusResendRequested = True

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

    ''' <summary>
    ''' 設定変更のために止めた撮影を再開する。失敗しても取得ループは動かし、映像停止の検知と自動復帰に任せる
    ''' </summary>
    Private Sub RestartCapture()
        If StartCamera(_cameraId) Then Return
        BasFunction.WriteLog("設定変更後に撮影を再開できませんでした。自動復帰を待ちます")
        _isCapturing = True
        _captureTask = Task.Run(AddressOf CaptureLoopWorker)
    End Sub

    Public Sub StopCamera() Implements ICameraProvider.StopCamera
        If _cameraId >= 0 AndAlso _isCapturing Then
            _isCapturing = False
            If _captureTask IsNot Nothing Then
                Try
                    _captureTask.Wait(20000)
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
        Dim recoveryCount As Integer = 0

        Dim droppedFrames As Integer = 0
        Dim lastDropLog As DateTime = DateTime.MinValue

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
                        BasFunction.WriteLog("カメラの映像が復帰しました。")
                        ' 停止していた時間が静止画で埋まらないよう、FFmpeg を起動し直す
                        _outputRestartRequested = True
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
                                Dim queueLimit As Integer = GetQueueLimit(CLng(outFrame.Width) * outFrame.Height * 3)
                                While _streamQueue.Count >= queueLimit
                                    Dim discarded As Mat = Nothing
                                    If _streamQueue.TryDequeue(discarded) Then
                                        If discarded IsNot Nothing Then discarded.Dispose()
                                        droppedFrames += 1
                                    End If
                                End While
                                If droppedFrames > 0 AndAlso (DateTime.Now - lastDropLog).TotalSeconds >= 60 Then
                                    BasFunction.WriteLog($"エンコードが追いつかず、映像を {droppedFrames} 枚捨てました。")
                                    droppedFrames = 0
                                    lastDropLog = DateTime.Now
                                End If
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
                            lastRecoveryTime = DateTime.Now.AddSeconds(CAPTURE_FIRST_RECOVERY_SEC - CAPTURE_RECOVERY_INTERVAL_SEC)
                            recoveryCount = 0
                            BasFunction.WriteLog("カメラから映像が届きません。自動復帰を開始します。")
                            SafeRaiseCaptureStalled(True)
                        End If

                        If (DateTime.Now - lastRecoveryTime).TotalSeconds >= CAPTURE_RECOVERY_INTERVAL_SEC Then
                            ' 初回はキャプチャの再開だけを試し、だめならカメラを開き直す（USBの抜き差しに対応）
                            recoveryCount += 1
                            Dim restarted As Boolean = False
                            If recoveryCount = 1 Then
                                ASI_SDK.ASIStopVideoCapture(_cameraId)
                                restarted = (ASI_SDK.ASIStartVideoCapture(_cameraId) = 0)
                            End If
                            If Not restarted Then TryReopenCamera()
                            lastRecoveryTime = DateTime.Now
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

    ''' <summary>
    ''' 1枚の大きさから、ためてよい枚数を決める（合計は 512MB か、搭載メモリの 1/8 の小さい方まで）
    ''' </summary>
    Public Shared Function GetQueueLimit(frameBytes As Long) As Integer
        Dim budget As Long = Math.Min(QUEUE_MAX_BYTES, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes \ 8)
        Return CInt(Math.Clamp(budget \ Math.Max(1L, frameBytes), QUEUE_MIN_FRAMES, QUEUE_MAX_FRAMES))
    End Function

    ''' <summary>
    ''' カメラを閉じて、同じカメラを探して開き直す（撮影スレッドから呼ぶ）。
    ''' 解像度・ビニング・ゲイン・冷却などは切断前の設定に戻す。
    ''' </summary>
    Private Function TryReopenCamera() As Boolean
        SyncLock ASI_SDK.Gate
            ASI_SDK.ASIStopVideoCapture(_cameraId)
            ASI_SDK.ASICloseCamera(_cameraId)

            For i As Integer = 0 To ASI_SDK.ASIGetNumOfConnectedCameras() - 1
                If Not _isCapturing Then Return False ' 切断操作が行われた

                Dim info As New ASI_SDK.ASI_CAMERA_INFO()
                If ASI_SDK.ASIGetCameraProperty(info, i) <> 0 OrElse info.Name <> _cameraName Then Continue For
                If ASI_SDK.ASIOpenCamera(info.CameraID) <> 0 Then Continue For

                If TryRestoreCamera(info.CameraID) Then
                    Dim idChanged As Boolean = (_cameraId <> info.CameraID)
                    _cameraId = info.CameraID
                    BasFunction.WriteLog($"カメラを開き直しました: {info.Name} (ID={info.CameraID})")
                    If idChanged Then RaiseEvent CameraIdChanged(info.CameraID)
                    Return True
                End If
                ASI_SDK.ASICloseCamera(info.CameraID)
            Next
        End SyncLock
        Return False
    End Function

    Private Function TryRestoreCamera(id As Integer) As Boolean
        If ASI_SDK.ASIInitCamera(id) <> 0 Then Return False
        ' 同じ機種が複数台ある時に、別のカメラを開かないようにする
        If _cameraSerial <> "" AndAlso ReadSerial(id) <> _cameraSerial Then Return False
        If ASI_SDK.ASISetROIFormat(id, _camWidth, _camHeight, _currentBin, ASI_SDK.ASI_IMG_TYPE.ASI_IMG_RAW8) <> 0 Then Return False
        ASI_SDK.ASISetStartPos(id, _startX, _startY)
        ASI_SDK.ReapplyRememberedControls(id)
        Return ASI_SDK.ASIStartVideoCapture(id) = 0
    End Function

    ''' <summary>シリアル番号を返す（非対応の機種では空文字）</summary>
    Private Shared Function ReadSerial(id As Integer) As String
        Dim sn(7) As Byte
        If ASI_SDK.ASIGetSerialNumber(id, sn) <> 0 Then Return ""
        Return Convert.ToHexString(sn)
    End Function

    Private Sub SafeRaiseCaptureStalled(isStalled As Boolean)
        Try
            RaiseEvent CaptureStalled(isStalled)
        Catch ex As Exception
        End Try
    End Sub

    ' ==========================================================
    ' 出力ループ：映像を1回だけ圧縮し、録画と配信へ配る（部品は OutputPipeline.vb）
    ' ==========================================================
    Private Sub StreamLoopWorker()
        Dim encoder As FfmpegRunner = Nothing
        Dim broadcaster As H264Broadcaster = Nothing
        Dim pump As Task = Nothing
        Dim nextEncoderStart As DateTime = DateTime.MinValue

        Dim lastW As Integer = 0
        Dim lastH As Integer = 0
        Dim lastEncoderPref As Integer = -1
        Dim videoBuffer() As Byte = Nothing

        Dim lastCleanupTime As DateTime = DateTime.MinValue ' 初回はすぐに実行
        Dim lastDiskCheckTime As DateTime = DateTime.MinValue

        ' 画面へ最後に通知した状態
        Dim streamState As OutputState = OutputState.Starting
        Dim recordState As OutputState = OutputState.Starting
        Dim reportStream As Action(Of OutputState, String) = Sub(st, detail) ReportOutput(OutputKind.Stream, st, detail, streamState)
        Dim reportRecord As Action(Of OutputState, String) = Sub(st, detail) ReportOutput(OutputKind.Record, st, detail, recordState)

        Dim streamBranch As New OutputBranch(AddressOf CreateStreamSession, reportStream)
        Dim recordBranch As New OutputBranch(AddressOf CreateRecordSession, reportRecord)

        While _isOutputRunning
            Try
                ' 自動お掃除（1時間ごと）と空き容量チェック（5分ごと）。別スレッドで実行し、映像を止めない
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

                If _statusResendRequested Then
                    _statusResendRequested = False
                    streamState = OutputState.Starting
                    recordState = OutputState.Starting
                End If

                ' 録画・配信を、現在の設定に合わせて起動・停止・再試行する
                Dim source As H264Broadcaster = If(encoder IsNot Nothing, broadcaster, Nothing)
                streamBranch.Poll(If(_isStreamEnabled, source, Nothing), _streamUrl)
                recordBranch.Poll(If(_isRecordEnabled, source, Nothing), $"{_recordSavePath}|{_splitMinutes}")

                Dim frame As Mat = Nothing
                If Not _streamQueue.TryDequeue(frame) Then
                    Thread.Sleep(10)
                    Continue While
                End If

                Using frame
                    ' エンコーダが落ちていれば、理由を通知して少し後に起動し直す
                    If encoder IsNot Nothing AndAlso Not encoder.IsAlive Then
                        Dim err As String = encoder.LastError
                        CheckEncoderFallback(encoder, err)
                        If _isStreamEnabled Then reportStream(OutputState.Failed, err)
                        If _isRecordEnabled Then reportRecord(OutputState.Failed, err)
                        StopEncoder(encoder, pump)
                        nextEncoderStart = DateTime.Now.AddSeconds(FFMPEG_RESTART_BACKOFF_SEC)
                    End If

                    ' 解像度・エンコーダ設定の変更時と、カメラの復帰時は、エンコーダから起動し直す
                    Dim encoderPref As Integer = My.Settings.EncoderPreference
                    If lastW <> frame.Width OrElse lastH <> frame.Height OrElse lastEncoderPref <> encoderPref OrElse _outputRestartRequested Then
                        _outputRestartRequested = False
                        If encoder IsNot Nothing Then
                            StopEncoder(encoder, pump)
                            DrainQueue() ' 停止を待っている間に溜まった古いフレームは捨てる
                        End If
                        lastW = frame.Width
                        lastH = frame.Height
                        lastEncoderPref = encoderPref
                        ReDim videoBuffer(lastW * lastH * 3 - 1)
                        nextEncoderStart = DateTime.MinValue
                    End If

                    If encoder Is Nothing AndAlso DateTime.Now >= nextEncoderStart Then
                        nextEncoderStart = DateTime.Now.AddSeconds(FFMPEG_RESTART_BACKOFF_SEC)
                        Dim encArgs As String = BasFunction.GetEncoderArgsFor(OUTPUT_FPS & ".0", OUTPUT_FPS, lastW, lastH, _forceSoftwareEncoder)
                        Dim args As String = $"{FFMPEG_COMMON_ARGS} -use_wallclock_as_timestamps 1 -f rawvideo -pix_fmt bgr24 -s {lastW}x{lastH} -i - {encArgs}-f h264 -"
                        Try
                            encoder = FfmpegRunner.Start("エンコード", args, Application.StartupPath, BasFunction.IsHardwareEncoderArgs(encArgs), readOutput:=True)
                            Dim newBroadcaster As New H264Broadcaster()
                            Dim output As System.IO.Stream = encoder.Output
                            broadcaster = newBroadcaster
                            pump = Task.Factory.StartNew(Sub() newBroadcaster.Pump(output), TaskCreationOptions.LongRunning)
                        Catch ex As Exception
                            Dim detail As String = "FFmpegを起動できません: " & ex.Message
                            If _isStreamEnabled Then reportStream(OutputState.Failed, detail)
                            If _isRecordEnabled Then reportRecord(OutputState.Failed, detail)
                        End Try
                    End If

                    If encoder IsNot Nothing Then
                        Marshal.Copy(frame.Data, videoBuffer, 0, videoBuffer.Length)
                        encoder.Write(videoBuffer, videoBuffer.Length, FFMPEG_WRITE_TIMEOUT_MS)
                    End If
                End Using

            Catch ex As Exception
                BasFunction.WriteLog("出力処理でエラーが発生しました: " & ex.Message)
                Thread.Sleep(1000)
            End Try
        End While

        ' エンコーダを先に閉じ、残りの映像を配り終えてから、録画と配信を閉じる
        If encoder IsNot Nothing Then StopEncoder(encoder, pump)
        Task.WaitAll(Task.Run(AddressOf streamBranch.Shutdown), Task.Run(AddressOf recordBranch.Shutdown))
    End Sub

    Private Shared Sub StopEncoder(ByRef encoder As FfmpegRunner, ByRef pump As Task)
        encoder.StopGracefully(FFMPEG_STOP_TIMEOUT_MS)
        If pump IsNot Nothing Then pump.Wait(2000)
        encoder.Release()
        encoder = Nothing
        pump = Nothing
    End Sub

    ' 圧縮済みの映像を受け取る引数。生の H.264 には時刻が無いので、フレーム番号から付ける
    Private Shared Function CopyInputArgs() As String
        Return $"{FFMPEG_COMMON_ARGS} -probesize 500000 -analyzeduration 1000000 -framerate {OUTPUT_FPS} -f h264 -i - -c copy -bsf:v setts=ts=N/{OUTPUT_FPS}/TB "
    End Function

    Private Function CreateStreamSession(source As H264Broadcaster) As OutputSession
        ' RTSPサーバーが落ちていれば起動し直してから配信する
        BasFunction.EnsureRtspServer()
        Dim url As String = BasFunction.ToPublishUrl(_streamUrl)
        BasFunction.CheckRtspReachable(url)
        Dim args As String = CopyInputArgs() & $"-rtsp_transport tcp -f rtsp {url}"
        Return New OutputSession(FfmpegRunner.Start("配信", args, Application.StartupPath), source, FFMPEG_WRITE_TIMEOUT_MS)
    End Function

    Private Function CreateRecordSession(source As H264Broadcaster) As OutputSession
        Dim folder As String = _recordSavePath
        Try
            System.IO.Directory.CreateDirectory(folder)
            KeepExistingRecording(folder)
        Catch ex As Exception
            Throw New System.IO.IOException("保存先を使用できません: " & ex.Message, ex)
        End Try

        ' 断片化MP4: 停電や強制終了でも、途中までの録画が再生できる
        Dim mp4Opts As String = If(USE_FRAGMENTED_MP4, "-segment_format_options movflags=+frag_keyframe+empty_moov+default_base_moof ", "")

        ' 保存先は引数に書かず、作業フォルダとして渡す。
        ' （-strftime は出力名全体を日時書式として扱うため、パスに % や一部の日本語が含まれると失敗する）
        Dim args As String = CopyInputArgs() &
            $"-f segment -segment_format mp4 {mp4Opts}-segment_time {_splitMinutes * 60} -segment_atclocktime 1 -reset_timestamps 1 -strftime 1 ""{RECORD_FILE_PREFIX}%Y%m%d_%H%M00.mp4"""
        Return New OutputSession(FfmpegRunner.Start("録画", args, folder), source, RECORD_WRITE_TIMEOUT_MS)
    End Function

    ''' <summary>HWエンコーダの失敗と判断できる場合は、以降ソフトウェアエンコードに切り替える</summary>
    Private Sub CheckEncoderFallback(encoder As FfmpegRunner, err As String)
        If Not encoder.IsHardware OrElse _forceSoftwareEncoder OrElse Not encoder.LooksLikeEncoderFailure() Then Return
        _forceSoftwareEncoder = True
        BasFunction.WriteLog($"HWエンコーダを使用できないため、ソフトウェアに切り替えます: {err}")
        Try
            RaiseEvent EncoderFallback(err)
        Catch ex As Exception
        End Try
    End Sub
    ''' <summary>
    ''' 配信・録画の状態が変わった時だけ、ログに残して画面へ通知する。
    ''' （5秒ごとの再起動が続いても、ログや通知があふれないようにする）
    ''' </summary>
    Private Sub ReportOutput(kind As OutputKind, state As OutputState, detail As String, ByRef lastState As OutputState)
        If state = lastState Then Return
        lastState = state

        Dim label As String = If(kind = OutputKind.Stream, "配信", "録画")
        If state = OutputState.Failed Then
            If String.IsNullOrWhiteSpace(detail) Then detail = "FFmpegが予期せず終了しました"
            BasFunction.WriteLog($"{label}に失敗しました（自動で再試行します）: {detail}")
        Else
            BasFunction.WriteLog($"{label}が正常に動作しています。")
        End If

        Try
            RaiseEvent OutputStatusChanged(kind, state, detail)
        Catch ex As Exception
        End Try
    End Sub

    ''' <summary>
    ''' 同じ分の中で録画を再開すると、同名のファイルを上書きしてしまうため、
    ''' 既にあるファイルを「_1」「_2」… を付けた名前に変えて残す。
    ''' </summary>
    Private Shared Sub KeepExistingRecording(folder As String)
        Dim baseName As String = System.IO.Path.Combine(folder, RECORD_FILE_PREFIX & DateTime.Now.ToString("yyyyMMdd_HHmm00", Globalization.CultureInfo.InvariantCulture))
        If Not System.IO.File.Exists(baseName & ".mp4") Then Return
        Dim n As Integer = 1
        While System.IO.File.Exists($"{baseName}_{n}.mp4")
            n += 1
        End While
        System.IO.File.Move(baseName & ".mp4", $"{baseName}_{n}.mp4")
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
                Dim freeGB As Double = 0
                If Not BasFunction.TryGetFreeSpaceGB(savePath, freeGB) Then
                    BasFunction.WriteLog("保存先の空き容量を確認できません: " & savePath)
                ElseIf freeGB < DISK_CRITICAL_GB Then
                    BasFunction.WriteLog($"空き容量が不足したため、録画を停止します (空き {freeGB:F1}GB)")
                    RaiseEvent DiskSpaceCritical()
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
