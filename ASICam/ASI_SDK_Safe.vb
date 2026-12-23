' ==========================================================
' カメラ設定値の読み書き（排他制御 ＋ 設定値の記憶）
'   USB切断からの自動復帰でカメラを開き直す間、画面側の読み書きを待たせる。
'   また、最後に送った設定値を覚えておき、開き直したカメラへ再送する。
' ==========================================================
Partial Public Class ASI_SDK

    ''' <summary>カメラの開き直しと、設定値の読み書きが同時に走らないようにするロック</summary>
    Public Shared ReadOnly Gate As New Object()

    Private Structure ControlSetting
        Public Value As Integer
        Public IsAuto As Integer
    End Structure

    Private Shared ReadOnly _lastControls As New Dictionary(Of ASI_CONTROL_TYPE, ControlSetting)()

    Public Shared Function ASISetControlValue(iCameraID As Integer, controlType As ASI_CONTROL_TYPE, lValue As Integer, bAuto As Integer) As Integer
        SyncLock Gate
            ' カメラが外れている間の操作も復帰後に反映できるよう、結果に関係なく記憶する
            _lastControls(controlType) = New ControlSetting With {.Value = lValue, .IsAuto = bAuto}
            Return NativeSetControlValue(iCameraID, controlType, lValue, bAuto)
        End SyncLock
    End Function

    Public Shared Function ASIGetControlValue(iCameraID As Integer, controlType As ASI_CONTROL_TYPE, ByRef plValue As Integer, ByRef pbAuto As Integer) As Integer
        SyncLock Gate
            Return NativeGetControlValue(iCameraID, controlType, plValue, pbAuto)
        End SyncLock
    End Function

    ''' <summary>記憶した設定値を消す（新しく接続する時に呼ぶ）</summary>
    Public Shared Sub ClearRememberedControls()
        SyncLock Gate
            _lastControls.Clear()
        End SyncLock
    End Sub

    ''' <summary>記憶した設定値を、開き直したカメラへすべて送り直す</summary>
    Public Shared Sub ReapplyRememberedControls(iCameraID As Integer)
        SyncLock Gate
            For Each kv In _lastControls
                NativeSetControlValue(iCameraID, kv.Key, kv.Value.Value, kv.Value.IsAuto)
            Next
        End SyncLock
    End Sub
End Class
