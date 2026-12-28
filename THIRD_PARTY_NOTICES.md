# サードパーティライセンス・外部バイナリの取り扱い

`VrcWindowRtsp` 本体（C# / .NET 8、外部NuGetパッケージ依存なし）は、配信処理のために以下の外部バイナリを子プロセスとして呼び出します。

---

## 1. MediaMTX (`tools\mediamtx.exe`)
- **公式サイト / リポジトリ**: https://github.com/bluenviron/mediamtx
- **ライセンス**: MIT License
- **再配布時の注意**: 同梱配布する場合は、著作権表示および MIT License 全文（`fetch-tools.ps1` 実行時は `tools\MEDIAMTX_LICENSE.txt` に保存）を同梱してください。

## 2. FFmpeg (`tools\ffmpeg.exe`)
- **公式サイト**: https://ffmpeg.org/
- **ライセンス**: ビルド構成により **LGPL v2.1+** または **GPL v2/v3**
- **再配布時の注意**:
  - `scripts\fetch-tools.ps1` が取得する `gyan.dev` の `ffmpeg-release-essentials` ビルドには **`libx264` が含まれるため GPL ライセンス** が適用されます。
  - **GPLビルドを同梱して配布する場合**：GPLライセンス文書（`tools\FFMPEG_LICENSE.txt`）の同梱、対応ソースコードの入手先明記、およびGPL条件の遵守が必要です。
  - 権利処理や容量の観点から、**配布ZIPには `VrcWindowRtsp.exe` のみを含め、利用者各自が `scripts\fetch-tools.ps1` や公式サイトから `ffmpeg.exe` を配置する運用**を推奨します。
  - LGPL準拠のFFmpegビルドを使用する場合は、`libx264` が無効になる点にご注意ください（ハードウェアエンコード NVENC / QSV / AMF のみ利用可能になります）。
