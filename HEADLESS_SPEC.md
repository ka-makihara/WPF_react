# GUI なし起動の仕様

画面なしでの起動、`--params`、複数対象の解決、装置の現在バージョンを反映した転送計画、および `--execute` による実転送に対応する。

## 起動と共通処理

- `--nogui` を指定すると、WPF を初期化せず、ウィンドウやダイアログを表示しない。指定しない場合は従来どおり GUI を起動する。初期対象は Windows x64。
- 設定読込、対象解決、転送計画、更新実行は GUI と CLI で共通化し、既存の Service を再利用する。GUI は画面上の選択と表示、CLI は引数の受付とコンソールへの入出力を担当する。
- 同一 exe の `--nogui` を優先する。現行の `WinExe` で PowerShell や CI が標準出力・標準エラーを捕捉し、終了を待って終了コードを取得できることを `--nogui --help` で先に検証する。制約が大きい場合は共通処理を呼ぶコンソール用 exe を追加し、GUI 用 exe は維持する。

端末から直接起動する場合、標準出力・標準エラーが継承されていなければ親端末のコンソールに接続して出力する。新しいコンソールウィンドウは作らない。ヘルプは標準出力に表示して `0`、未対応の引数は標準エラーに理由を出して `2` を返す。

```powershell
.\WpfApp1_cmd.exe --nogui --help
```

PowerShell で対話入力が不要な場合は、次のようにパイプを使うと終了を待ち、終了コードを取得できる。

```powershell
& .\WpfApp1_cmd.exe --nogui --help | Out-Host
$LASTEXITCODE
```

`--step` の確認にキーボードから回答する場合は、通常の PowerShell ターミナルで `Start-Process -NoNewWindow -Wait` を使い、`| Out-Host` などのパイプは付けない。PowerShell が終了まで待つため、アプリが同じコンソールから入力を受け取れる。質問末尾の `:` の後、同じ行に回答を入力して Enter を押す（例：`Y (Yes) / N (No) / Q (Quit) : y`）。対話コンソールでは質問前の未読入力を破棄する。リダイレクトした標準入力は従来どおり順に読む。

対話確認がある場合、ファイルログに実行ファイルのパス、標準入力の種類、各質問から回答受信までの経過時間を `[Input]` として記録する。入力した文字列そのものは記録しない。

```powershell
$paramsFile = (Resolve-Path -LiteralPath '.\test.yaml').Path
$process = Start-Process -FilePath '.\WpfApp1_cmd.exe' -NoNewWindow -Wait -PassThru `
    -ArgumentList ('--nogui --dry-run --step=unit --params "{0}"' -f $paramsFile)
$process.ExitCode
```

## 起動パラメーター

| オプション | 動作 |
|---|---|
| `--params <ファイル>` | 起動オプションをまとめた YAML ファイルを読み込む。同じ項目をコマンドラインで指定した場合はコマンドラインを優先する。複数値も追加ではなく項目ごと置き換える。 |
| `--config <ファイル>` | 埋め込み `config.yaml` に追加するユニットリンクの JSON を指定する。GUI・CLI 共通。グループ名の定義（機種別名を含む）が同じ場合は、既存メンバーを残して未登録のメンバーのみを追加し、転送モードなどの既存設定は変更しない。未定義のグループは新規追加する。 |
| `--line`、`--machine`、`--module` | 転送計画または実転送では、いずれも必須。同じオプションの繰り返し、または `--params` 内の YAML リストで複数指定できる。 |
| `--dataFolder <フォルダー>` | 更新データのフォルダーを指定する。 |
| `--log-file <ファイル>` | ファイルへのログの出力先を指定する。GUI なし起動ではコンソールにも出力する。 |
| `--dry-run` | 装置の `UpdateCommon.inf` を取得し、対象と転送計画を出力する。LCU の `/MCFiles` には INF 取得用のコマンド別一時領域を作成し、取得後にその領域だけを片付ける。更新ファイルの転送、装置側の INF 更新、`/MCFiles` 全体の消去は行わない。 |
| `--execute` | 実転送を明示的に許可する。`--dry-run` と `--execute` のどちらか一方だけを `true` にする。YAML に `dry-run: true` がある場合、実転送に切り替えるには `--dry-run=false --execute` と指定する。 |
| `--backup <フォルダー>` | 実転送前に、各モジュールの上書き対象（装置側 INF に記載のあるファイル）と装置側 INF を保存する。保存先は実行ごとのサブフォルダーに分ける。省略時はバックアップしない。 |
| `--ftp` | SFTPを使用せずFTPで接続する。省略時はSFTP接続を試し、失敗時はFTPへフォールバックする。同一LCUへの以降の接続もFTPを使用する。 |
| `--inspection[=true\|false]` | 実転送したファイルの内容と更新後の INF のバージョンを検査する。省略時は埋め込み設定に従う。 |

対象はライン → 装置 → モジュールの順に絞り込む。

- `--machine=all` と `--module=all` は、選択済みの親の配下を対象とする。`--line=all`、項目の省略による全件選択、同じ項目での `all` と個別名の混在は認めない。
- 複数の親に同名の項目がある場合、条件に合うそれぞれを対象にする。同一の親の下で同名項目を区別できない場合、または明示した名前が選択範囲のどこにも見つからない場合は実行前にエラーにする。
- 計画では、解決した対象を `ライン / 装置 / モジュール` の形で出力する。モジュールごとの見出しは `#################### Plan ライン / 装置 / モジュール: N file(s)` とする。

`run.yaml` の例：

```yaml
line: ["Line A", "Line B"]
machine: ["Machine 1", "Machine 2"]
module: all
config: '.\unitLink.json'
dataFolder: 'D:\UpdateData'
log-file: '.\logs\update.log'
```

```powershell
.\WpfApp1_cmd.exe --nogui --params .\run.yaml --dry-run | Out-Host
.\WpfApp1_cmd.exe --nogui --params .\run.yaml --module "Module 1" --module "Module 2" --dry-run | Out-Host
```

2 番目の例では、`module: all` をコマンドラインで指定した 2 つのモジュールに置き換える。

第一段階の入力は展開済みの更新データ。Nexim と LCU のライン情報で対象モジュールを解決し、既存 Service で装置側 INF と更新元を照合する。モジュール別の計画にはファイル件数と、グループ内のユニットごとに `[グループ名] ユニット名 現在バージョン ==> アップデートバージョン` を出力する。バージョン情報がない場合は `N/A` と表示する。INF の取得に失敗した場合、候補だけで成功扱いにはしない。取得失敗・キャンセル時には LCU 側の一時ファイルが残る場合がある。GUI の実転送中は GUI 側が `/MCFiles` を消去するため、同じ LCU でプレビューを同時に実行しない。

相対パスは起動時の作業ディレクトリ基準。`--log-file` の指定先は既存ファイルを上書きしないため、実行ごとに異なるパスを指定する。省略時はユーザーのローカルアプリデータ配下にログを新規作成する。終了コードは `0` が正常終了、`2` が引数不正、`3` が対象解決エラー、`4` が実行エラー、`5` がキャンセル。

exe を直接実行すると Visual Studio の起動プロファイルは適用されない。プロファイルで Nexim の接続を上書きしている環境では、同じ接続設定を `--params` の `dbHost`（ホスト名とポート）、`dbName`（Oracle サービス名）、`dbUser`、`dbPass` に指定する。`dbHost` の既定は `localhost:1521`。資格情報を含む YAML はローカルに保存し、リポジトリには登録しない。Nexim の取得に失敗した場合、CLI は Oracle エラー番号（取得できた場合）と確認項目を表示する。接続文字列や資格情報の値は出力しない。

## 継続確認

| 指定 | 確認のタイミング |
|---|---|
| 指定なし | 確認しない。CI・バッチ実行で入力待ちを発生させない。 |
| `--step=machine` | 計画中に装置の区切りを表示する。入力確認は実転送の開始前のみ。 |
| `--step` または `--step=module` | 計画中にモジュールの区切りを表示する。入力確認は実転送の開始前のみ。 |
| `--step=unit` | `-------------------- [Step:unit  xx/yy]`（モジュール内のグループ番号 / 候補グループ数）に続いてグループ内のユニットを表示し、その後で `Y` / `Yes`（採用）、`N` / `No`（そのグループだけ除外）、`Q` / `Quit`（途中終了）を求める。大小文字は区別しない。実転送時は開始前にも確認する。 |

`--step=unit` は標準入力を使う。`N` でも次のグループの確認へ進み、モジュールごとの `[Plan result]` には採用したファイル件数と、採用したグループ・ユニットの一覧を出力する。`Q`、入力終了、または `Ctrl+C` では残りのグループとモジュールを処理せず、終了コード `5` で中止する。ドライランは計画の表示で終了し、転送開始の最終確認は行わない。ドライランでの `--step=machine` と `--step=module` は区切り表示のみで、入力を求めない。

**実転送（第二段階）**：`--execute` と `--step` を指定した場合は、全対象の転送計画を作成・表示した後、転送開始前に一度だけ最終確認する。`--step=unit` のグループごとの確認は計画作成時に行い、採用したグループだけを最終計画に含める。最終確認で `Y` / `Yes` を入力した場合に限り転送を開始する。`N` / `No` はグループ単位のスキップではなく実行全体の中止を意味し、バックアップや転送を開始せず終了コード `5` を返す。回答の大小文字は区別しない。

実転送では、承認後に資格情報・LCU の空き容量を確認し、`--backup` 指定時は全対象のバックアップが成功してから転送を始める。採用したグループだけを転送し、各グループの開始を `[Transfer  xx/yy]`（モジュール内の転送グループ番号 / 採用グループ数）で表示する。完了したグループを装置側 INF に反映する。転送・INF 更新・有効な検査がすべて成功したモジュールのみ `/MCFiles` 配下を片付ける。失敗または中止した時点で後続モジュールには進まず、自動ロールバックは行わない。

INFの検査では、転送計画時に取得した装置側INFの全セクションを基準とし、転送成功ユニットは新バージョン、それ以外は元のバージョンを期待する。新規に転送成功したユニットも検査する。期待セクションの欠落、不一致、取得・読込失敗は失敗となる。GUI版も同じ期待値構築と判定を使う。

**運用上の前提**：`/MCFiles` は共有領域のため、同じ LCU を対象とする GUI・CLI（CLI 同士を含む）は、別 PC・別セッションからでも同時に実行しない。追加の排他制御は設けない。計画作成後に更新元ファイルや装置側の状態を変更しない。

`--step` 以外の確認ダイアログや入力待ちは設けない。容量不足など継続判断が必要な場合は、理由を記録して停止する。終了コードでは正常終了、引数不正、対象なし、実行失敗、キャンセルを区別する。

`ignore_unit: true` のとき、既存グループの構成メンバーに登録されていないユニットは `Unknown` グループにまとめる。通常の更新条件を満たすユニットだけを計画に `[Unknown]` と表示する。`false`（既定）では GUI なしの計画には表示しない。GUI のユニット一覧では `false` でも `Unknown` に表示するが、選択・転送はできない。

`ignore_unit: false` で装置側 INF に未登録のユニットは、同じグループの登録済みユニットまで選択解除せず、そのユニットだけを転送対象外にする。

## 導入と自動テスト

1. **初期版**：画面なしの起動、引数と `--params` の検証、複数対象の解決、転送計画の出力までを実装する。GUI の通常起動、コンソール出力と終了コード、CLI 上書きで対象が意図せず広がらないこと、GUI と CLI が同じ入力から同じ計画を作ること、`--dry-run` のリモート書き込みが INF 取得用の一時領域に限られることを確認する。
2. **実転送**：`--execute` と `--step` を既存のサービスに接続済み。承認拒否、転送・検査・INF 更新の失敗、成功時のみの後始末を自動テストで確認する。コンテナ上の代表1モジュール・2ファイルについて、更新データの内容とバージョンを変えてGUI版と比較済み。全機種・全ユニットおよび実装置では未検証。

現行の処理構成は [ARCHITECTURE.md](./ARCHITECTURE.md) を参照。

### 検査スクリプト

#### 検査No.を指定する実行

Windows の `WPF_react` フォルダーで Python から実行する。Python 3、PowerShell 7 (`pwsh`)、Visual Studio の MSBuild・C++ ビルドツール、.NET 9 SDK と復元済みの依存関係が必要。GUI検査には操作可能なデスクトップ、対象に応じてアプリのビルド済み依存DLL・DB・LCUが必要。

```powershell
python .\Run-Inspection.py --no=BAK-001
python .\Run-Inspection.py --no=BAK-001 --output "C:\検査結果"
python .\Run-Inspection.py --no=BAK
python .\Run-Inspection.py --service --no=BAK
python .\Run-Inspection.py --gui --no=GUI-033
python .\Run-Inspection.py --other --allow-live-transfer
python .\Run-Inspection.py --service --gui --allow-live-transfer
python .\Run-Inspection.py --list
```

`Run-Inspection.py` は `--line` を受け付けず、全ラインを対象とする。LINE-1固定の検査・実転送は従来どおりLINE-1で実施する。GUI・実転送の対象を含む場合、実施前にDB上のラインのLCU情報取得を確認する。接続不可またはタイムアウトのラインは未稼働と表示し、そのラインを必要とするシナリオを未実行として他の検査を続行する。全ラインを照合する `Tree` シナリオは、いずれかのラインが未稼働なら全体を未実行とする。その他のLINE-1固定シナリオはLINE-1が稼働していれば実行する。GUIアプリ自体は全ラインへ接続を試みる。

未実行を含む検査No.は、一部が実行されても合否を記録せず未判定となり、終了コードは非ゼロとなる。結果フォルダーに `line-status.json`、`line-probe.log` と `skipped-scenarios.txt`（未実行がある場合）を保存する。DBエラー、HTTPエラー応答、不正なLCUデータや安全確認の失敗は未稼働に分類せずエラーとする。事前確認後の異常、特に書き込み開始後に復元・安全確認ができない場合は後続を中止する。

`--no` は完全な検査No.または接頭辞を指定する。接頭辞 `BAK` はBAK-007を含む全BAK項目に一致する。`--no` は複数回指定できる。`--service`、`--gui`、`--other` はそれぞれ機能検査、GUI検査、その他を選択し、複数指定できる。`--no` との併用では選択シート内の該当No.に絞り込み、一致しない指定はエラーとなる。シート・No.を指定しない場合は機能検査とGUI検査の全件で、その他は含まない。`--list` は選択対象と検査内容を表示するだけで実行しない。実行時は検査仕様書の検査内容と期待結果を表示し、実行コマンドは実行別ログに記録する。

実転送を含む選択には、実行前に装置とLCUを専有し `--allow-live-transfer` を指定する。シート・No.を指定しない全件も実転送を含むため、そのままでは安全のため実行されない。GUI検査は実転送以外でも装置のロック・解除やLCUの一時ファイル作成を伴うものがあり、同様に対象環境を専有する。GUI操作中はマウスやキーボードを使わない。`--launch-settings` で設定を変更できる。`--output` で結果の保存先フォルダーを指定でき、従来の `--results-root` も同じ意味で使用できる。指定先に実行別フォルダーを作成し、ログと結果を記入した検査仕様書などを保存する。相対パスはコマンド実行時の作業フォルダーからの相対パスとなる。

機能テストはNo.に対応するxUnitテストを選んで実行する。GUI-030/031/033は個別の確認が可能。GUI-023/024など複数No.が同じGUI・実転送シナリオを共有する場合は、そのシナリオ全体を一度実行し、共有される未選択No.を実行前に表示する。GUI-023/024の `OptionsVirtual` はGUI-030/031/033も確認し、`LIVE-001`～`LIVE-008` の実転送も共通シナリオである。検査仕様書には選択したNo.だけを記録する。

既定では `Logs` の実行別フォルダーに仕様書をコピーし、コピーの過去の実施日・合否・証跡を消去する。指定されたNo.の全シナリオが正常終了した場合に合格を記録し、xUnitが失敗した場合は失敗を記録する。GUI・実転送のスクリプト異常終了、テスト未実行、スキップ等は合否を記入せず未判定とし、終了コードは非ゼロとする。GUI・実転送の異常終了時は、環境に変更が残った可能性があるため後続の検査を中止する。詳細は実行別フォルダーのコンソールログ、TRX、証跡一覧を確認する。元の検査仕様書は変更しない。

#### 個別スクリプトを直接実行

以下はPowerShellでの個別実行方法。

追加の機能結合テストは一時フォルダーとフェイク通信を使い、外部装置へ接続しない。`InfBackupTransferIntegrationTests` は更新元・装置側INFから選択パスを作り、GUIなし版の準備後の全体制御を通してバックアップ・モジュール転送・INF更新・未選択ファイルを照合する。複数モジュールで2番目のバックアップを失敗させ、どのモジュールも転送されず3番目のバックアップに進まないことも確認する。事前の接続・認証・計画生成自体はフェイク化対象外。`BackupTransferIntegrationTests` はGUIでも使う更新開始ゲートと結果表示を検査し、GUIの実際の全体制御は下記 `BackupFailureSecond` で別途検査する。

`UpdateDataLoadService_LoadTests` と `HeadlessPreviewTests` は内部のテスト用resolver差し替え口から、2番目のユニットでIO・アクセス拒否・引数例外を発生させる。部分データを破棄しGUI向けの読込エラーに変換すること、およびGUIなしの実行計画が接続前に停止することを確認する。通常実行では辞書によるグループ解決を使用する。実GUIの停止・表示は、resolver例外ではなくINF不存在と排他ロックを使う `DataFailure` で別途確認する。

```powershell
# GUIなしの既存テスト（TRXを保存）
.\Run-FunctionalTests.ps1

# 代表2ファイルの実転送：GUIあり／GUIなしの連続実行と比較
.\Run-LiveComparison.ps1 -AllowLiveTransfer

# 単独実行またはGUI検査時の内容不一致注入
.\Run-LiveFunctionalTests.ps1 -AllowLiveTransfer -Mode Headless
.\Run-LiveFunctionalTests.ps1 -AllowLiveTransfer -Mode Gui
.\Run-LiveFunctionalTests.ps1 -AllowLiveTransfer -Mode GuiMismatch

# 仮想INF・binファイルでGUIから実転送（正常／検査用INF不一致／転送中キャンセル）
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario Success
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario InfMismatch
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario Cancel
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario Progress
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario PathChange
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario PathMismatch
.\Run-GuiVirtualTransferTests.ps1 -AllowLiveTransfer -Scenario FileMismatch

# 仮想INF・binファイルで192.168.50.11～15を順に実転送
.\Run-LiveInfMatrixTests.ps1 -AllowLiveTransfer
# 一部の装置だけを検査する場合
.\Run-LiveInfMatrixTests.ps1 -AllowLiveTransfer -Device 11,12
```

実転送は `LINE-1 / Machine_1 / 1-L`（`192.168.50.11`）の `Palette`、`Palette_FPGA` のみを更新する。`2-L`（`.12`）は未選択装置としてファイル全体の前後ハッシュを照合する。DB・WebAPIで接続先を確認し、接続設定はローカルの `launchSettings.json` を使う。LCU_1（`.10`）と両装置を実行中は専有し、`MCFiles` を空にする。他のアプリや利用者と同時に使用しない。GUI実行中はマウスとキーボードを操作しない。

各回は更新データと装置状態のコピーを作り、更新内容とバージョンを変更して検査する。終了時に対象の2ファイルとINFを復元し、装置全体のハッシュを確認する。未選択装置は変更も復元もせず、不一致をエラーとして報告する。成功時にアプリはLCUの `MCFiles` 全体を削除する。`GuiMismatch` は専用ビルドで検査用ダウンロードの内容を変更し、失敗表示と `MCFiles` の保持を確認した後、内容が想定どおりの場合に限り証跡を保存し対象ファイルを片付ける。想定外の残留物は削除しない。異常終了時の残留物は確認してから対処する。実行結果には装置のコピーが含まれ、1回につき数十MB以上の空き容量が必要。

装置の実ファイルは IP フォルダー直下の `System3` を対象にする。更新元の旧形式 `/Fuji/System3/Program/Peripheral/` は維持し、装置側への転送と更新後INFでは `/System3/Program/Peripheral/` として照合する。バックアップINFの旧形式パスは元の表記を維持し、その参照先も確認する。

個別スクリプトの既定の結果保存先は `Logs`。ただし `Run-LiveComparison.ps1` の既定は `%LOCALAPPDATA%\PeripheralTool\LiveComparisonResults`。`-ResultsRoot` で変更できる。GUIの選択・確認等は `FlaUiSmoke\Run-GuiTests.ps1` を使用するが、シナリオによって複数装置のロックやLCUへの一時ファイル作成を行うため、対象の全装置とLCUを専有してから実行する。

```powershell
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Tree
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario TreeFailure
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario DataFailure
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario RefreshFailure
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario RefreshException
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Folder
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Modules
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Versions
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario VersionFailure
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario VersionFallback
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Units
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Parents
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario OptionsVirtual
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Confirmation
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario BackupFailure
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario BackupFailureSecond
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario BackupFolderFailure
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario BackupCancel
```

`Folder`、`Parents`、`Confirmation`、`BackupFailure`、`BackupCancel`、`VersionFailure`、`VersionFallback`、`RefreshFailure`、`RefreshException` はLCU_1と装置 `192.168.50.11` を専有し、開始時に `MCFiles` が空であることを確認する。装置全体を保存して前後のSHA-256を比較し、予期しない変更は自動復元せず報告する。障害注入シナリオは転送抑止ガード付きの専用ビルドを作る。取消時には、LCU上に残るファイルが元装置のバックアップ対象と一致することを確認して証跡に保存し、既知のファイルと空フォルダーのみを削除する。想定外の残留物は保持してエラーとする。終了操作のテストでは、アプリの終了処理が `C:\DecompBin` を削除するため、そのフォルダーが存在する場合は終了操作を実行せず停止する。

`Modules`、`Versions`、`Units`、`Options`、`Selection` はLCU_1と装置 `192.168.50.11`～`192.168.50.14` を専有する。各モジュールの接続先、空の `MCFiles`、4装置の前後のSHA-256を確認し、想定外の残留物や変更を保持して報告する。

`TreeFailure` は受信待ちを行わない専有済みローカルポートをDB接続先として起動し、取得エラー表示と転送抑止を確認する。`RefreshFailure` と `RefreshException` は正常表示後のライン情報再取得にエラー応答または不正XMLを注入し、エラー表示と古い対象の転送抑止、再取得成功時の復帰を確認する。`Versions` は4モジュールの表示全行について保存した装置INFと更新元INFのVersionを独立照合する。`VersionFailure` は通常モードの装置INFダウンロード失敗を注入し、エラーコード `0E000004` と対象を示すエラー表示と一覧非表示を確認する。`VersionFallback` は管理者モードでも同じエラー表示を確認し、更新データへのフォールバックが全行で `Undefined` と表示され、装置取得成功として記録されないことを確認する。バックアップ・転送時に装置INFの取得に失敗した場合も、進捗表示を閉じた後、同じエラーコードと対象を通知する。

`DataFailure` は専用の一時更新データを使い、INF不存在と排他ロックをそれぞれ起動時に発生させる。GUIがエラーコードと説明を表示し、対象一覧が空で転送が無効になることを確認する。DB接続先は受信待ちをしないローカルポートに変更し、設定されたDBとLCUには接続しない。

`OptionsVirtual` は同一／異なるバージョン、装置未登録、グループ未設定、更新禁止、更新ファイル欠落を含む仮想INFと `.bin` ファイルを使用する。4モジュールについて `ignore_unit` と `ignore_version` の4通りを実行し、各行の表示・選択可否とALL／ユニット／ツリーの選択連動を確認する。専用ビルドで装置INFの取得後にローカルの一時コピーのみを置き換え、装置側INFは変更しない。Windows画面、LCU_1、`.11`～`.14` を専有し、装置全体の前後SHA-256とLCUステージングを確認する。起動時にはLINE-2も読み取る。

`TreeFailure` は2026-11-27の実行で、DB接続失敗のログ出力後にエラーダイアログを検出できずタイムアウトした例が1回ある。この実行中にマウス操作があったと使用者から申告があり、結果への影響は不明。直後の再実行と追加の3回は成功した。

`RefreshFailure` は開発中に転送ボタンを検出できず1回失敗し、進捗ダイアログ終了待ちで2回タイムアウトした。その後の実行は連続3回成功し、`RefreshException` も成功したが、タイムアウトの原因は未特定。

2026-12-02には `RefreshException` で転送ボタンの再検出がタイムアウトした。アプリログには進捗ダイアログ終了済みと記録されており、このエラーだけでは進捗ダイアログが残ったとは判定できない。調査時の単独4回と `python .\Run-Inspection.py --gui --no GUI-001` の全4シナリオは成功した。再発時の確認用に、転送ボタンの再検出タイムアウト時はアプリログと同じフォルダーへ `.uia.txt`（UI要素ツリー）と `.png`（アプリ画面）を保存するようにした。

2026-12-03の再発時の診断では、画面は正常に復帰し（ダイアログなし、転送ボタンは無効表示）、タイムアウト直後のUI要素ツリーにも `StartTransferButton` が画面内に存在した。一方、ウィンドウからの子孫一括検索（`FindFirstDescendant`）は30秒間見つけられなかった。ライン情報の再取得失敗でツリー項目が作り直された後、UI Automationの子孫一括検索が要素を返さなくなることが原因と判断した（アプリの不具合ではない）。このため、ハーネスの要素検索は子孫一括検索で見つからない場合に子要素を1階層ずつたどって再検索する。たどって見つかった場合はコンソールに `NOTE: <AutomationId> was found only by walking child elements.` と出力する。同日の `OptionsVirtual`（GUI-030）では、アプリログに `Copla_App=unsupported` が記録されていたにもかかわらず状態表示が「未サポート」と判定されず失敗した。行内の状態アイコン（`UnitStatus`、MaterialDesignの `PackIcon`）はUI Automationのピアを持たず、子要素をたどっても検出されない（再実行で「未検出」を確認）。このため、アプリは行（`UnitRow`）の `AutomationProperties.ItemStatus` を「更新可否|更新状態」（例: `False|未サポート`）とし、ハーネスは選択可否と選択不可の行の状態をそこから読み取る（DataGridの行ピアは `ItemType` を常に空で返すため使用できない）。機種未サポート（GUI-032）のツリー項目の状態アイコン（`TreeItemStatus`）も同様に公開されないため、ツリー項目の `AutomationProperties.ItemStatus` にアイコンの説明（`IconToolTipText`、例: `未サポート`）を公開し、ハーネスはそこから読み取る。同日のGUI-032再実行では、装置のチェックボックスのクリック位置に別プロセスのウィンドウ（`Input Capture Window`）が重なり、15秒待っても解消せず失敗した。クリック位置が他プロセスに覆われている間は、待機中に1秒に1回アプリのウィンドウを前面に出し直す。失敗時のメッセージには、覆っているプロセスの名前も含める。覆っていたのはリモートデスクトップ接続（mstsc）の常に最前面の接続バーだったため、テスト中はリモートデスクトップ接続を最小化する。その後の再実行ではクリック位置がデスクトップ（explorer）となり、アプリのウィンドウ自体がその位置になかった。原因調査のため、クリックを中止したときは対象とウィンドウの位置・状態をメッセージに含め、画面全体のスクリーンショット（`*.click-screen.png`）を保存する。この診断により、ツリーがLINE-2側までスクロールされ、LINE-1 / Machine_1のチェックボックスが表示範囲の上に隠れていたことが分かった。チェックボックスのクリック位置がツリーや一覧の表示範囲外の場合は、親の項目（ツリー項目・行）を表示範囲までスクロールしてからクリックする。前回バージョンの取得には子要素の再検索を適用し、失敗時は実際に読み取った状態（または未公開）をメッセージに含める。

`Run-GuiVirtualTransferTests.ps1` は専用ビルドと仮想INF・ファイル名を内容とする `.bin` ファイルを使用し、`.11` のINFと試験用ファイルを一時的に変更する。`--config` で転送グループを選択し、未選択グループを残す。バックアップ中の進捗、終了制限、Path/FuserPathとINFのバックアップ内容、グループの進捗と成功ログ順、転送後の選択状態、情報再取得後のバージョン表示と装置INFを確認する。`Success` は同一パスの正常転送、`InfMismatch` は検査用ローカルINFのVersionのみを変更した不一致表示を確認する。GUIでのPath/FuserPath変更は `PathChange`、1ファイルずつの進捗は `Progress`、転送後ファイル検査不一致時の後続停止は `FileMismatch` で確認する。

転送結果の「いいえ」を押した後は、結果ダイアログが非表示になり、転送・終了ボタンが表示され、終了ボタンが有効になるまで最大30秒待つ。転送ボタンの存在だけで復帰完了とは判定しない。タイムアウト時は `transfer.uia.txt` と `transfer.png` にUI要素ツリーと画面を保存する。ハーネスの出力は `transfer-console.log` に保存するとともにコンソールにも表示し、内部の失敗理由を確認できるようにする。

GUIハーネス（`ActualTreeInspection.cs`）の要素操作は、ダイアログのアニメーション中にUI Automationが一時的に要素を見失う場合に備えて、次のように待機する。
- 要素の取得: 見つかるまで200ms間隔で最大15秒再試行する。UI Automationの一時的な例外は「未検出」として扱い、再試行する。
- ボタン操作（OK／いいえ／承認／取消／転送開始／終了）: 表示中かつ有効になるまで待ち、さらに300ms待ってから押す。
- 操作後のボタン復帰確認: 即時判定せず、表示中かつ有効になるまで最大15秒待つ。無効であるべきことの確認は従来どおり即時に判定する。
- ツリーのラベルと選択チェックボックス: クリック位置に別要素（オーバーレイ等）がある間は最大15秒再試行し、300ms待ってからクリックする。チェックボックスはクリック後、期待値になるまで最大3秒待つ。

待機時間は環境変数 `FLAUI_ELEMENT_TIMEOUT_SECONDS`（既定15）と `FLAUI_ACTION_SETTLE_MS`（既定300）で変更できる。待機は合否条件を緩めない。期待状態にならない場合は従来どおり失敗とする。

`Cancel` はVirtual-Aの2ファイルを装置に送信した後、検査用ダウンロードを待機させて画面からキャンセルする。Virtual-Bの装置への送信とINF配備が開始されないこと、進捗終了・ボタンと状態の復帰、中断のログ、装置INFが試験前のままであることを確認する。選択ファイルは装置への送信前にLCUへまとめてアップロードされる。初回実行では進捗ダイアログを二重に閉じてアプリが終了したため修正し、再実行で成功した。検査を有効にした転送ではグループの成功ログ（`=OK:`）が検査成功後に記録されるため、待機点ではVirtual-Aの送信（`UploadFiles End` と送信APIの完了）を確認し、成功ログが未記録であることを確認する。キャンセル後もVirtual-Aは成功として記録されない。2026-12-03には、待機点でVirtual-Aの成功ログを要求する古い判定のため失敗した（アプリの不具合ではない）。

`Progress` は Path/FuserPath のない3ユニットをそれぞれ1ファイル・1グループに分け、各グループの送信後検査を待機させる。画面でグループ名、転送中ステータス、ファイルごとの進捗500／1000、750／1000、1000／1000と成功ログ順を確認する。1ファイルずつのシナリオにより、個別ファイルの送信に対応する進捗更新を確認する。

`PathChange` は選択済みの MatrixA の Path/FuserPath と MatrixB の Path を、装置INFの旧パスから更新元INFの新パスへ変更する。新ファイルが転送され、装置INFに新しいパスとVersionが反映され、旧ファイルと未選択ユニットは保持されることを確認する。旧パスのファイルは上書き対象ではないため、バックアップは装置INFのみとなる。

`PathMismatch` は Folder モードで MatrixA を選択し、未選択ユニット MatrixUntouched と同名のグループに、そのユニットの更新パスとは異なるファイルを含める。ファイル転送と MatrixA の更新後も MatrixUntouched の成功ログがなく、装置INFの Version/Path と未選択状態が変わらないことを確認する。不一致は通常のフォルダー展開で作り、進捗確認にはダウンロード待機の注入を使用する。

`FileMismatch` は Virtual-A の送信後、装置からの検査用ダウンロードを待機させ、検査用ローカルコピーの1バイトだけを変更する。GUIに不一致ログと失敗件数が出てユニットの成功ログが記録されず、Virtual-Bの送信とUpdateCommon.inf配備を開始しないことを確認する。検査を有効にした場合、結果画面の成功数は内容検査が成功したファイル数であり、不一致ファイルは含めない。検査を無効にした場合は従来どおり送信成功ファイル数を表示する。INF検査の失敗はファイル検査の成功件数とは別に失敗として表示される。検査用コピーの改変は装置ファイルには及ばない。LCU残留物は想定ファイルを照合・保存してから限定削除する。

事前にWindows画面、LCU_1、`.11` と `.12` を専有し、`MCFiles` を空にする。起動時にはLINE-2も読み取る。終了時には保存コピーの不変、試験用INF・ファイルの内容と無関係ファイルの不変を確認したうえで、`.11` の元INFを復元し、試験ファイルを削除して装置全体のSHA-256を照合、`.12` の不変も確認する。不一致・キャンセルケースの想定どおりのLCU残留物は証跡保存後に限定削除する。異常終了時のLCU残留物や想定外データは自動削除せず報告する。仮想ファイルは旧版・新版ともファイル名を内容とするため、内容差による転送確認ではない。画面再取得検査およびキャンセル検査の初回失敗時、装置は復元し、保持されたLCUデータを照合・保存後に限定削除した。

`Folder` は一時的な更新データを作成し、画面からフォルダーを選択して2ユニットの名前・バージョンと欠落ファイルのログ警告および画面表示を照合する。装置情報の取得後、ファイルがあるユニットは選択でき、欠落ユニットはALL選択でも選択できないことを確認する。転送自体は実施しない。

`BackupCancel` は障害注入でバックアップの取得処理を待機させ、バックアップ中のタイトル、進捗バー、終了ボタンの無効状態を確認してからキャンセルする。正常完了時の進捗表示とFuserPathのバックアップはこのシナリオでは確認しない。

`BackupFailureSecond` と `BackupFolderFailure` は障害注入専用ビルドで3モジュールを選び、1番目のバックアップ完了後、2番目のINFダウンロードまたはFTPフォルダー作成を失敗させる。後者はフォルダー作成時に例外を注入する。3番目のバックアップと全対象の更新が開始されないこと、失敗表示を確認する。更新抑止ガードが作動した場合もテスト失敗とする。Windows画面、LCU_1、`.11`～`.13` を専有し、装置全体の前後SHA-256とLCUステージングを確認する。起動時にはLINE-2も読み取る。

`Run-LiveInfMatrixTests.ps1` はGUIなしで、`--config` による仮想グループとグループ未所属のユニットを使用する。選択した各装置のINFを試験用に置き換え、Versionの一致・不一致、装置INFの `Attribute=2`、装置側未登録、`ignore_unit` の条件を変える。`Path` / `FuserPath` を旧名から新名に変更し、新ファイルを配置してINFを更新すること、旧ファイルが残ることを確認する。試験用ファイルの拡張子は `.bin`、内容はファイル名のみ。送信グループ、装置ファイル、INFの全セクション・キー、バックアップのファイルとINFを照合する。

この検査ではLCU_1と指定した全装置を実行中専有し、`MCFiles` を空にする。元の `Fuji` を装置ごとに保存し、終了時に元INFを復元、試験用ファイルのみ削除して、全ファイルのSHA-256を元の状態と照合する。復元前には保存コピーの不変、INFが元・試験前・想定される試験後のいずれかであること、試験用ファイルが期待する内容であること、および無関係ファイルの不変を確認する。想定外の変更は自動で削除・復元せず、エラーとして報告する。実行結果と元のコピーは `Logs` または `-ResultsRoot` の指定先に残る。

2026-11-27の `.11` 検査では、実転送結果の照合後、復元判定関数のスコープ誤りで復元前に停止した。装置のINFと試験ファイルを保存済みの試験後証跡と照合し、無関係ファイルの不変を確認したうえで元のINFを復元し、試験ファイルを限定削除した。装置全体のSHA-256一致とLCUステージングが空であることを確認済み。関数のスコープ修正後に再実行し、自動復元まで成功した。

これらのスクリプトは検査仕様の全項目を自動化したものではない。一部の複数対象結合検査は未実装または部分実装。2026-11-30の再検査では `PathMismatch`、`PathChange`、`FileMismatch`、`InfMismatch` が成功した。途中の自動操作・判定の失敗やタイムアウトと、検査ごとの仕様書コピーを含む結果は `Logs` に保存した。`PathChange` の結果ダイアログを閉じた後にタイムアウトした例があるが、原因は未特定。検査項目全体の判定と残る条件は各結果の仕様書を参照。
