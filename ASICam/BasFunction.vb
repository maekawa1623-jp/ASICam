Imports OpenCvSharp
Imports OpenCvSharp.Extensions

Module BasFunction

    ' ==========================================================
    ' ★ .NETデザイナーのバグ(WFO1000)を完全にシャットアウトするため、
    '    カメラの状態変数とZWOCam本体をすべてモジュール側に集約します！
    '    モジュール内のPublic変数は、プロジェクト内のどこからでも直接変数名だけで呼び出せます。
    ' ==========================================================
    Public CamID As Integer = -1
    Public HasCooler As Boolean = False
    Public _isUpdatingUI As Boolean = False
    Public _isInitializing As Boolean = True
    Public ZWOCam As New ClsZwoCamera()

    ' ==========================================================
    ' ★【追加】画像調整用パラメータ
    ' ==========================================================
    ' 💡 コントラストと明るさ、明暗差補正(WDR)はOpenCV(ClsZwoCamera)側でソフトウェア処理します
    Public _contrastVal As Double = 1.0  ' α倍 (1.0 = 変化なし。範囲 0.0〜3.0程度)
    Public _brightnessVal As Integer = 0 ' β足す (0 = 変化なし。範囲 -100〜100程度)
    Public _wdrOn As Boolean = False     ' 明暗差補正(CLAHE) ON/OFF

    ' 👇 ★この1行を追加します（デフォルト値を3.0とします）
    Public _claheClipVal As Double = 3.0

    ' 💡 ガンマはZWO SDK側でハードウェア処理します
    Public _gammaVal As Integer = 50     ' 範囲 1〜100 (Default: 50)

    ' ★この1行を BasFunction.vb のPublic変数が並んでいる場所に追記してください
    Public _rtspServerProcess As System.Diagnostics.Process = Nothing
    ' 💡【追加】このアプリ自身が起動した mediamtx かどうか（他用途の mediamtx を誤って終了させないため）
    Public _rtspServerOwned As Boolean = False

    ' ==========================================================
    ' RTSPサーバー（mediamtx.exe）の起動・終了管理
    '   画面側は「必要かどうか」を伝えるだけで、起動と復旧は配信ループが行う。
    ' ==========================================================
    Private ReadOnly _rtspLock As New Object()
    Private _rtspServerWanted As Boolean = False
    Private _rtspLastLog As String = ""

    ''' <summary>配信を始める時に呼ぶ（以降、配信ループがサーバーの起動と復旧を行う）</summary>
    Public Sub RequestRtspServer()
        SyncLock _rtspLock
            _rtspServerWanted = True
            _rtspLastLog = ""
        End SyncLock
    End Sub

    ''' <summary>サーバーが動いていなければ起動する。配信ループが FFmpeg を起動する直前に呼ぶ。</summary>
    Public Sub EnsureRtspServer()
        SyncLock _rtspLock
            If Not _rtspServerWanted Then Return
            Try
                If _rtspServerProcess IsNot Nothing AndAlso Not _rtspServerProcess.HasExited Then Return
                ReleaseRtspServerProcess()

                ' 他で起動済みの mediamtx は「借りる」だけで、終了はさせない
                Dim existing = System.Diagnostics.Process.GetProcessesByName("mediamtx")
                For Each p In existing
                    p.Dispose()
                Next
                If existing.Length > 0 Then Return

                Dim serverPath As String = System.IO.Path.Combine(Application.StartupPath, "mediamtx.exe")
                If Not System.IO.File.Exists(serverPath) Then
                    LogRtsp("mediamtx.exe が見つかりません: " & serverPath)
                    Return
                End If

                Dim startInfo As New System.Diagnostics.ProcessStartInfo()
                startInfo.FileName = serverPath
                ' mediamtx.yml は作業フォルダから読まれる。指定しないと、タスクスケジューラ等から
                ' 起動した時に設定が見つからず、配信を拒否される。
                startInfo.WorkingDirectory = Application.StartupPath
                startInfo.CreateNoWindow = True
                startInfo.UseShellExecute = False
                _rtspServerProcess = System.Diagnostics.Process.Start(startInfo)
                _rtspServerOwned = True

                ' 起動直後に終了した場合（ポートの競合・設定の誤り等）は記録し、次の再試行に任せる
                If _rtspServerProcess.WaitForExit(500) Then
                    LogRtsp($"RTSPサーバーが起動直後に終了しました (終了コード {_rtspServerProcess.ExitCode})")
                    ReleaseRtspServerProcess()
                Else
                    LogRtsp("RTSPサーバーを起動しました。", always:=True)
                End If
            Catch ex As Exception
                LogRtsp("RTSPサーバーを起動できません: " & ex.Message)
            End Try
        End SyncLock
    End Sub

    ''' <summary>このアプリが起動した mediamtx だけを終了させる</summary>
    Public Sub StopRtspServerIfOwned()
        SyncLock _rtspLock
            _rtspServerWanted = False
            Try
                If _rtspServerOwned AndAlso _rtspServerProcess IsNot Nothing AndAlso Not _rtspServerProcess.HasExited Then
                    _rtspServerProcess.Kill()
                End If
            Catch ex As Exception
            End Try
            ReleaseRtspServerProcess()
        End SyncLock
    End Sub

    Private Sub ReleaseRtspServerProcess()
        If _rtspServerProcess IsNot Nothing Then _rtspServerProcess.Dispose()
        _rtspServerProcess = Nothing
        _rtspServerOwned = False
    End Sub

    ' 再試行のたびに同じ内容を書かないようにする
    Private Sub LogRtsp(message As String, Optional always As Boolean = False)
        If Not always AndAlso message = _rtspLastLog Then Return
        _rtspLastLog = message
        WriteLog(message)
    End Sub

    ''' <summary>
    ''' FFmpeg の送信先URLを返す。画面のURLがこのPCを指す場合は 127.0.0.1 に置き換える。
    ''' （mediamtx.yml で、配信の受付をこのPC自身からだけに制限しているため）
    ''' </summary>
    Public Function ToPublishUrl(url As String) As String
        Dim uri As Uri = Nothing
        If Not Uri.TryCreate(url, UriKind.Absolute, uri) OrElse Not IsThisComputer(uri.Host) Then Return url
        Return New UriBuilder(uri) With {.Host = "127.0.0.1"}.Uri.AbsoluteUri
    End Function

    ''' <summary>
    ''' 配信先に接続できるか確かめ、できなければ例外を投げる。
    ''' （接続できない相手を指定すると FFmpeg はエラーも出さずに固まるため、先に調べる）
    ''' </summary>
    Public Sub CheckRtspReachable(url As String)
        Dim uri As Uri = Nothing
        If Not Uri.TryCreate(url, UriKind.Absolute, uri) OrElse uri.Host = "" Then Throw New ArgumentException("配信先URLが正しくありません")
        Dim port As Integer = If(uri.Port > 0, uri.Port, 554)
        Using client As New System.Net.Sockets.TcpClient()
            Dim connected As Boolean = False
            Try
                connected = client.ConnectAsync(uri.Host, port).Wait(3000)
            Catch ex As AggregateException
            End Try
            If Not connected Then Throw New System.IO.IOException($"配信先に接続できません: {uri.Host}:{port}")
        End Using
    End Sub

    Private Function IsThisComputer(host As String) As Boolean
        If host.Equals("localhost", StringComparison.OrdinalIgnoreCase) OrElse
           host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) Then Return True
        Dim ip As System.Net.IPAddress = Nothing
        If Not System.Net.IPAddress.TryParse(host, ip) Then Return False
        If System.Net.IPAddress.IsLoopback(ip) Then Return True
        Try
            Return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().
                Any(Function(ni) ni.GetIPProperties().UnicastAddresses.Any(Function(a) a.Address.Equals(ip)))
        Catch ex As Exception
            Return False
        End Try
    End Function

    <System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet:=System.Runtime.InteropServices.CharSet.Unicode, SetLastError:=True, EntryPoint:="GetDiskFreeSpaceExW")>
    Private Function GetDiskFreeSpaceEx(directory As String, ByRef freeForUser As ULong, ByRef total As ULong, ByRef totalFree As ULong) As <System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)> Boolean
    End Function

    ''' <summary>
    ''' 保存先の空き容量(GB)を取得する。DriveInfo と違い、NAS（\\server\share）でも取得できる。
    ''' </summary>
    Public Function TryGetFreeSpaceGB(folder As String, ByRef freeGB As Double) As Boolean
        Try
            Dim target As String = System.IO.Path.GetFullPath(folder)
            ' まだ作られていないフォルダなら、存在する親フォルダで調べる
            While Not System.IO.Directory.Exists(target)
                target = System.IO.Path.GetDirectoryName(target)
                If String.IsNullOrEmpty(target) Then Return False
            End While
            If Not target.EndsWith("\"c) Then target &= "\"

            Dim freeForUser, total, totalFree As ULong
            If Not GetDiskFreeSpaceEx(target, freeForUser, total, totalFree) Then Return False
            freeGB = freeForUser / (1024.0 * 1024.0 * 1024.0)
            Return True
        Catch ex As Exception
            Return False
        End Try
    End Function

    ' ==========================================================
    ' 動作ログ（無人運用中に何が起きたかを後から確認するため）
    '   保存先: %LOCALAPPDATA%\ASICam\logs\ASICam_yyyyMMdd.log（30日で自動削除）
    ' ==========================================================
    Private Const LOG_KEEP_DAYS As Integer = 30
    Private ReadOnly _logLock As New Object()
    Private _lastLogCleanup As DateTime = DateTime.MinValue

    Public ReadOnly Property LogFolder As String
        Get
            Return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ASICam", "logs")
        End Get
    End Property

    Public Sub WriteLog(message As String)
        System.Diagnostics.Debug.WriteLine(message)
        Try
            SyncLock _logLock
                System.IO.Directory.CreateDirectory(LogFolder)
                If _lastLogCleanup.Date <> DateTime.Today Then
                    _lastLogCleanup = DateTime.Today
                    For Each oldLog In New System.IO.DirectoryInfo(LogFolder).GetFiles("ASICam_*.log")
                        If oldLog.LastWriteTime < DateTime.Now.AddDays(-LOG_KEEP_DAYS) Then oldLog.Delete()
                    Next
                End If
                Dim logPath As String = System.IO.Path.Combine(LogFolder, $"ASICam_{DateTime.Now:yyyyMMdd}.log")
                System.IO.File.AppendAllText(logPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}")
            End SyncLock
        Catch ex As Exception
            ' ログが書けなくても録画・配信は続ける
        End Try
    End Sub

    ''' <summary>
    ''' OpenCVのMat形式（映像フレーム）をWindows FormsのPictureBoxで
    ''' 表示できるBitmap形式に変換します。
    ''' </summary>
    Public Function MatToBitmap(ByVal mat As Mat) As System.Drawing.Bitmap
        If mat IsNot Nothing AndAlso Not mat.Empty() Then
            Return BitmapConverter.ToBitmap(mat)
        End If
        Return Nothing
    End Function

    ''' <summary>
    ''' カメラから現在の設定値（SDKコントロール）を取得し、UIのラベルやスライダーを更新する
    ''' </summary>
    Public Sub UpdateUIFromCamera()
        If CamID = -1 Then Return

        _isUpdatingUI = True

        Dim val As Integer = 0
        Dim isAuto As Integer = 0

        ' ==========================================
        ' 1. ゲイン取得と反映
        ' ==========================================
        If ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_GAIN, val, isAuto) = 0 Then
            ' 範囲外エラー防止チェック
            If val >= FrmMain.TrkbGain.Minimum AndAlso val <= FrmMain.TrkbGain.Maximum Then
                FrmMain.TrkbGain.Value = CInt(val)
            End If
            FrmMain.LblGain.Text = $"Gain: {val} {(If(isAuto = 1, "(Auto)", ""))}"
        End If

        ' ==========================================
        ' 2. 露出取得と反映
        ' ==========================================
        If ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_EXPOSURE, val, isAuto) = 0 Then
            Dim valMs As Integer = CInt(val / 1000.0)
            ' 範囲外エラー防止チェック
            If valMs >= FrmMain.TrkbExp.Minimum AndAlso valMs <= FrmMain.TrkbExp.Maximum Then
                FrmMain.TrkbExp.Value = valMs
            End If
            FrmMain.LblExp.Text = $"Exp: {valMs} ms {(If(isAuto = 1, "(Auto)", ""))}"
        End If

        ' ==========================================
        ' 3. ホワイトバランス(赤・青)取得と反映
        ' ==========================================
        Dim rVal As Integer = 0, bVal As Integer = 0
        Dim rAuto As Integer = 0, bAuto As Integer = 0

        ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_WB_R, rVal, rAuto)
        ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_WB_B, bVal, bAuto)

        ' スライダーにも追随させる (範囲外チェック付き)
        If rVal >= FrmMain.TrkbWbR.Minimum AndAlso rVal <= FrmMain.TrkbWbR.Maximum Then
            FrmMain.TrkbWbR.Value = rVal
        End If
        If bVal >= FrmMain.TrkbWbB.Minimum AndAlso bVal <= FrmMain.TrkbWbB.Maximum Then
            FrmMain.TrkbWbB.Value = bVal
        End If

        FrmMain.LblWb.Text = $"WB (R/B): {rVal} / {bVal} {(If(rAuto = 1 OrElse bAuto = 1, "(Auto)", ""))}"

        ' ==========================================================
        ' 💡【問題解決】4. ガンマの定期取得・反映を完全にストップ
        ' ==========================================================
        ' ※ 手動操作中にタイマーが古い値を上書きする競合バグを避けるため、
        '    ここでの更新処理は完全に無効化（コメントアウト）しました。
        ' ==========================================================
        'If ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_GAMMA, val, isAuto) = 0 Then
        '    _gammaVal = val
        '    If val >= FrmMain.TrkbGamma.Minimum AndAlso val <= FrmMain.TrkbGamma.Maximum Then
        '        FrmMain.TrkbGamma.Value = val
        '    End If
        '    FrmMain.LblGamma.Text = $"Gamma: {val}"
        'End If

        ' ==========================================
        ' ★【追加】6. センサー温度の取得 (非冷却カメラでも取得可能)
        ' ==========================================
        If ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_TEMPERATURE, val, isAuto) = 0 Then
            Dim currentTemp As Double = val / 10.0
            FrmMain.LblSensorTemp.Text = $"温度: {currentTemp:F1}℃"
        End If

        ' ==========================================
        ' ★【追加】7. 冷却パワー（ペルチェ素子の稼働率）の取得
        ' ==========================================
        If HasCooler Then
            ' 💡 ASI_COOLER_POWER_PERC ではなく ASI_COOLER_POWER を指定します
            If ASI_SDK.ASIGetControlValue(CamID, ASI_SDK.ASI_CONTROL_TYPE.ASI_COOLER_POWER, val, isAuto) = 0 Then
                FrmMain.LblCoolerPower.Text = $"冷却パワー: {val}%"
            End If
        End If


        _isUpdatingUI = False
    End Sub

    ''' <summary>
    ''' カメラがサポートする制御項目の限界値を取得し、UIのTrackBarに反映します
    ''' </summary>
    Public Sub InitializeCameraTrackBars()
        Dim numControls As Integer = 0
        If ASI_SDK.ASIGetNumOfControls(CamID, numControls) <> 0 Then Return

        For i As Integer = 0 To numControls - 1
            Dim caps As New ASI_SDK.ASI_CONTROL_CAPS()
            If ASI_SDK.ASIGetControlCaps(CamID, i, caps) = 0 Then
                Select Case caps.ControlType
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_GAIN
                        SetTrackBarRange(FrmMain.TrkbGain, caps)
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_EXPOSURE
                        Dim minMs As Integer = CInt(caps.MinValue / 1000)
                        Dim maxMs As Integer = CInt(caps.MaxValue / 1000)
                        If maxMs > 5000 Then maxMs = 5000

                        FrmMain.TrkbExp.Minimum = minMs
                        FrmMain.TrkbExp.Maximum = maxMs

                        Dim defMs As Integer = CInt(caps.DefaultValue / 1000)
                        If defMs > maxMs Then defMs = maxMs
                        If defMs < minMs Then defMs = minMs
                        FrmMain.TrkbExp.Value = defMs
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_WB_R
                        SetTrackBarRange(FrmMain.TrkbWbR, caps)
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_WB_B
                        SetTrackBarRange(FrmMain.TrkbWbB, caps)
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_GAMMA
                        SetTrackBarRange(FrmMain.TrkbGamma, caps)

                    ' 💡【設定漏れ修正】USB帯域の限界値をカメラから取得し、Tagと初期値を安全に自動同期！
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_BANDWIDTHOVERLOAD
                        SetTrackBarRange(FrmMain.TrcUsbBandwidth, caps)
                        ' ラベルのTagにメーカー推奨デフォルト値をしっかり記憶させる
                        FrmMain.LblUsbBandwidth.Tag = caps.DefaultValue
                        FrmMain.TrcUsbBandwidth.Value = caps.DefaultValue
                        FrmMain.LblUsbBandwidth.Text = $"USB帯域 (Def: {caps.DefaultValue}%): {caps.DefaultValue}%"


                    ' 💡【ここを追加】目標温度の限界値（例: -40℃ 〜 30℃）をカメラから自動取得してスライダーに適用する
                    Case ASI_SDK.ASI_CONTROL_TYPE.ASI_TARGET_TEMP
                        SetTrackBarRange(FrmMain.TrcTargetTemp, caps)
                End Select
            End If
        Next
    End Sub

    Private Sub SetTrackBarRange(ByVal trk As TrackBar, caps As ASI_SDK.ASI_CONTROL_CAPS)
        trk.Minimum = caps.MinValue
        trk.Maximum = caps.MaxValue
        Dim val = caps.DefaultValue
        If val < trk.Minimum Then val = trk.Minimum
        If val > trk.Maximum Then val = trk.Maximum
        trk.Value = val
    End Sub

    ''' <summary>
    ''' 配信先URLに使う、このPCのIPv4アドレスを返す（見つからなければ 127.0.0.1）。
    ''' 選ぶ順番は GetAddressRank を参照。
    ''' </summary>
    Public Function GetLocalIPAddress() As String
        Dim bestIP As String = "127.0.0.1"
        Dim bestRank As Integer = Integer.MaxValue

        Try
            For Each ni In System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                If ni.OperationalStatus <> System.Net.NetworkInformation.OperationalStatus.Up Then Continue For

                Dim isWired As Boolean = (ni.NetworkInterfaceType = System.Net.NetworkInformation.NetworkInterfaceType.Ethernet)
                Dim isWifi As Boolean = (ni.NetworkInterfaceType = System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211)
                If Not isWired AndAlso Not isWifi Then Continue For

                Dim ipProps = ni.GetIPProperties()
                Dim hasGateway As Boolean = ipProps.GatewayAddresses.Any(
                    Function(g) g.Address.AddressFamily = System.Net.Sockets.AddressFamily.InterNetwork AndAlso
                                Not g.Address.Equals(System.Net.IPAddress.Any))
                Dim isVirtual As Boolean = IsVirtualAdapter(ni.Description)

                For Each unicast In ipProps.UnicastAddresses
                    If unicast.Address.AddressFamily <> System.Net.Sockets.AddressFamily.InterNetwork Then Continue For

                    Dim ip As String = unicast.Address.ToString()
                    Dim rank As Integer = GetAddressRank(ip, hasGateway, isVirtual, isWired)
                    If rank < bestRank Then
                        bestRank = rank
                        bestIP = ip
                    End If
                Next
            Next
        Catch ex As Exception
            WriteLog("IPアドレスの取得中にエラーが発生しました: " & ex.Message)
        End Try

        Return bestIP
    End Function

    ''' <summary>
    ''' アドレスの優先順位（小さいほど優先）。
    ''' 1) 自動割り当て(169.254.x.x)でない  2) ゲートウェイがある  3) 仮想アダプタでない  4) 有線
    ''' ゲートウェイを仮想かどうかより先に見るのは、Hyper-V の外部スイッチでは仮想側が実際のLANのアドレスを持つため。
    ''' </summary>
    Public Function GetAddressRank(ip As String, hasGateway As Boolean, isVirtual As Boolean, isWired As Boolean) As Integer
        Return If(ip.StartsWith("169.254."), 8, 0) + If(hasGateway, 0, 4) + If(isVirtual, 2, 0) + If(isWired, 0, 1)
    End Function

    ''' <summary>アダプタの説明から、仮想マシンやVPNの仮想アダプタかどうかを判定する</summary>
    Public Function IsVirtualAdapter(description As String) As Boolean
        Dim keywords = {"virtual", "vmware", "hyper-v", "tap-", "wintun", "wireguard", "tailscale", "zerotier", "vpn"}
        Return keywords.Any(Function(k) description.Contains(k, StringComparison.OrdinalIgnoreCase))
    End Function

    ' ==========================================================
    ' ★【追加】GPUの判定結果を記憶する変数（毎回調べると重いのでキャッシュします）
    ' ==========================================================
    Public _hasIntel As Boolean = False
    Public _hasNvidia As Boolean = False
    Public _hasAmd As Boolean = False
    Public _isGpuChecked As Boolean = False

    ''' <summary>
    ''' アプリ起動時に1回だけPCのGPUをチェックします
    ''' </summary>
    Public Sub CheckGpuCapabilities()
        If _isGpuChecked Then Return
        Try
            Dim searcher As New System.Management.ManagementObjectSearcher("SELECT Name FROM Win32_VideoController")
            For Each obj As System.Management.ManagementObject In searcher.Get()
                Dim gpuName As String = obj("Name").ToString().ToLower()
                If gpuName.Contains("nvidia") Then _hasNvidia = True
                If gpuName.Contains("amd") OrElse gpuName.Contains("radeon") Then _hasAmd = True
                If gpuName.Contains("intel") Then _hasIntel = True
            Next
        Catch ex As Exception
        End Try
        _isGpuChecked = True
    End Sub

  ''' <summary>
    ''' PCに搭載されているGPUを判定し、自動選択されるエンコーダの名前を返します
    ''' </summary>
    Public Function GetAutoDetectedEncoderName() As String
        If Not _isGpuChecked Then CheckGpuCapabilities()

        If _hasNvidia Then Return "NVIDIA NVENC"
        If _hasAmd Then Return "AMD AMF"
        If _hasIntel Then Return "Intel QSV"
        Return "ソフトウェア (libx264)"
    End Function

    ' ※ -bf 0 は必須。録画・配信へ渡す生の H.264 には時刻が無く、Bフレームがあると順序を復元できない
    ''' <summary>
    ''' ソフトウェアエンコード（libx264）の引数
    ''' </summary>
    Public Function GetSoftwareEncoderArgs(fpsStr As String, gopSize As Integer) As String
        ' -pix_fmt yuv420p が無いと、BGR入力から High 4:4:4 で出力され、多くのブラウザ・再生機器で再生できない
        Return $"-c:v libx264 -pix_fmt yuv420p -preset veryfast -tune zerolatency -crf 20 -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 "
    End Function

    ''' <summary>
    ''' 生成済みのエンコード引数がハードウェアエンコーダを使うものかどうか
    ''' </summary>
    Public Function IsHardwareEncoderArgs(args As String) As Boolean
        Return Not String.IsNullOrEmpty(args) AndAlso Not args.Contains("libx264")
    End Function

    ' 💡【追加】H.264 ハードウェアエンコーダ（NVENC/QSV/AMF）の多くは幅・高さ 4096px が上限
    Public Const HW_ENCODER_MAX_SIZE As Integer = 4096

    ''' <summary>
    ''' 解像度とフォールバック状態を考慮して、実際に使うエンコード引数を返します。
    ''' ・forceSoftware = True（実行時にHWエンコーダが失敗した）の場合はソフトウェア
    ''' ・解像度がHWエンコーダの上限を超える場合もソフトウェア
    ''' </summary>
    Public Function GetEncoderArgsFor(fpsStr As String, gopSize As Integer, width As Integer, height As Integer, forceSoftware As Boolean) As String
        If forceSoftware OrElse width > HW_ENCODER_MAX_SIZE OrElse height > HW_ENCODER_MAX_SIZE Then
            Return GetSoftwareEncoderArgs(fpsStr, gopSize)
        End If
        Return GetOptimalEncoderArgs(fpsStr, gopSize)
    End Function

    ''' <summary>
    ''' PCの搭載GPUを判定し、最も安全なエンコード引数を生成します（キャッシュ利用で爆速化）
    ''' </summary>
    Public Function GetOptimalEncoderArgs(fpsStr As String, gopSize As Integer) As String
        If Not _isGpuChecked Then CheckGpuCapabilities()

        Dim pref As Integer = My.Settings.EncoderPreference
        Dim softwareArgs As String = GetSoftwareEncoderArgs(fpsStr, gopSize)

        Select Case pref
            Case 1 ' QSV
                If _hasIntel Then Return $"-c:v h264_qsv -preset fast -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 " Else Return softwareArgs
            Case 2 ' NVENC
                If _hasNvidia Then Return $"-c:v h264_nvenc -preset fast -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 " Else Return softwareArgs
            Case 3 ' AMF
                If _hasAmd Then Return $"-c:v h264_amf -quality speed -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 " Else Return softwareArgs
            Case 4 ' ソフトウェア
                Return softwareArgs
            Case Else ' 0 (自動判定)
                If _hasNvidia Then Return $"-c:v h264_nvenc -preset fast -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 "
                If _hasAmd Then Return $"-c:v h264_amf -quality speed -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 "
                If _hasIntel Then Return $"-c:v h264_qsv -preset fast -b:v 8M -maxrate 8M -bufsize 4M -r {fpsStr} -g {gopSize} -bf 0 "
                Return softwareArgs
        End Select
    End Function

End Module