# ColmiRingVRCBridge

ColmiRingVRCBridge は、COLMI などの QRing 互換スマートリングから Bluetooth Low Energy（BLE）で心拍数を取得し、OSC で VRChat のアバターパラメーターに送信します。

## 対応機材と動作環境

### 動作確認済みの機材

- リング
  - COLMI R06
- Android HMD
  - PICO 4 Ultra

### Amazfit Helio Ring（試験対応）

Windows 版と Android 版で、スキャン一覧の `Amazfit Helio Ring` を選んで接続し、初回にそのリングの Huami AuthKey（16進32桁）を入力します。鍵は Bluetooth アドレスごとに、Windows では DPAPI、Android では Android Keystore で保護して保存します。手動接続時は空欄で保存済みの鍵を使い、再入力すると更新できます。 [AuthKey の準備](https://gadgetbridge.org/basics/pairing/huami-xiaomi-server/)

認証後に標準心拍通知 `2A37` を購読し、Zepp OS の心拍 endpoint `0x001D` に開始と1秒周期の継続要求を送ります。受信した BPM は既存の OSC 設定で出力します。電池 endpoint `0x0029` が列挙された場合は残量と充電状態も取得します。公開テストベクトルの出典は同系の Helio Strap です。この Bridge と Helio Ring 実機の組み合わせでの連続受信は未検証です。 [プロトコル資料](https://github.com/perezjuanj/OpenCircuit/blob/3bed75ae1fed7160972b42cab5a929ce854d8353/docs/ZEPP_PROTOCOL.md)

### インストール先

| 端末 | 動作要件 | 導入手順 |
| --- | --- | --- |
| Windows PC | Windows x64、BLE 対応 | [Windows 版](windows/README.md) |
| Android HMD | Android 10 以降、BLE 対応 | [Android 版](android/README.md) |

## 共通の OSC 設定

初期設定の送信先は `127.0.0.1:9000/UDP`、OSC アドレスは `/avatar/parameters/VRCOSC/Heartrate/Value`、OSC の型は `Int` です。VRChat で OSC を有効にし、アバターパラメーターの型をアプリの設定と揃えてください。

HMD 内の VRChat に送る場合は、初期設定の送信先を使います。HMD から PC 上の VRChat に送る場合は、同じネットワークに接続した PC の LAN IP アドレスを送信先に指定します。 [Android 版の OSC 設定](android/README.md#vrchat-osc)

## ライセンス

[MIT](LICENSE)
