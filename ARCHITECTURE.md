# 更新ツールのアプリケーション全体像

## GUI自動検査の試行

### スクリプトから実行

対話可能なWindowsで、アプリの x64 Debug ビルド、.NET 9 SDK、FlaUiSmoke の復元済み依存関係を用意します。装置の情報取得を行う検査には、アプリのexeと同じフォルダーに x64 の `mcAccount.dll` が必要です。`WPF_react` フォルダーから、チェックボックス連携とオプション別検査を一括実行できます。

アプリのビルド例（Visual Studio C++ ビルドツールが必要。MSBuild のパスは環境に合わせて変更）:

```powershell
$solutionDir = (Get-Location).Path.TrimEnd('\') + '\'
& 'C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe' `
  .\WpfApp1_cmd\WpfApp1_cmd.csproj /t:Build /p:Configuration=Debug /p:Platform=x64 "/p:SolutionDir=$solutionDir"
```

```powershell
.\FlaUiSmoke\Run-GuiTests.ps1
```

既定の `Selection` は `Modules`、`Units`、`Parents`、`Options` の順に実行します。`-Scenario Smoke`、`Tree`、`Modules`、`Units`、`Parents`、`Options`、`Confirmation`、`BackupFailure` で個別実行もできます。`Smoke` は実機接続しません。`Tree` はDBとLCUからツリー情報を読み取り、その他の実機検査はさらに対象装置をロック・解除し、LCU上に一時ファイルを作成・削除します。既定の選択検査は `LINE-1 / Machine_1` の4モジュールを対象とし、バックアップや更新ファイルの転送は行いません。実行中はマウスとキーボードを操作しないでください。

必要に応じて `-AppExe`、`-LaunchSettings`、`-ResultsRoot` で場所を指定できます。装置情報を取得する検査は、指定したexeと同じフォルダーに `mcAccount.dll` がない場合、実機に接続する前にエラー終了します。FlaUiSmoke は実行時にビルドします。通常のアプリのビルドと依存関係の復元は自動では行いません。パッケージ不足時は `dotnet restore .\FlaUiSmoke\FlaUiSmoke.csproj` を実行してください。

```powershell
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario Confirmation
.\FlaUiSmoke\Run-GuiTests.ps1 -Scenario BackupFailure
```

`Confirmation` は代表の `LINE-1 / Machine_1 / 1-L` で対象なしの開始不可、1ユニット選択時の確認画面、キャンセル後の選択・ボタン状態を検査します。専用バックアップ先が作られずバックアップ・転送ログが出ないことを確認しますが、装置側ファイルやINFの前後比較は未実装です。

`BackupFailure` は隔離環境でバックアップを開始し、FTPダウンロードを失敗させ、エラー表示と更新を開始しないことを確認します。通常の更新抑止判定も検査し、さらに万一バックアップが成功した場合の更新防止ガードを有効にします。GUI-006のキャンセル、終了操作などは未自動化です。このシナリオだけはVisual StudioのMSBuildとC++ビルドツールで障害注入専用アプリを結果フォルダー内にビルドし、ビルドログも保存します。通常のアプリ出力は上書きしません（中間ビルドファイルは共有します）。`-AppExe` を指定する場合は同じ `GuiTestFaultInjection=true` の専用ビルドが必要です。専用ビルドを通常利用しないでください。

専用ビルドのFTPクライアントには、指定名のダウンロード失敗、ダウンロードしたローカルコピーの内容変更、または転送後検査用コピーの取得待機と変更を注入する仕組みがあります。GUI-009のファイル不一致検査では、検査失敗後に後続グループと UpdateCommon.inf 配備が開始されないことを確認します。通常ビルドには障害注入機構は含まれません。

結果は既定で `%LOCALAPPDATA%\PeripheralTool\GuiTestResults` に実行ごとの新規フォルダーを作成して保存し、場所を表示します。各シナリオの標準出力・標準エラーと、実機アプリのログを保存します。ログには接続先などの情報が含まれます。終了コードは成功 `0`、失敗時は非ゼロ、`Options` で両オプションの差を確認できなかった場合は `3` です。`Units` で部分選択に必要なユニットが不足した場合は、その検査が `SKIP` と表示されるため、結果ログも確認してください。

以下はスクリプトを使わずに各検査を直接実行する方法です。

`FlaUiSmoke` は、アプリと同じ `LogListBox` のソースを使う検証画面を別プロセスで起動し、FlaUI（UIA3）でログ行を探して選択し、画面の選択結果が変化することを確認します。メイン画面やLCU接続、バックアップ、転送は実行しません。対話可能なWindowsデスクトップと.NET 9 SDKが必要です。

```powershell
dotnet run --project .\FlaUiSmoke\FlaUiSmoke.csproj
```

`PASS` と終了コード `0` は成功、それ以外は失敗です。検証用ウィンドウは実行後に閉じます。この試行は実アプリのメイン画面全体を検証するものではありません。

### 実アプリのツリー検査

対話可能なWindows上で、実アプリをビルドしてから明示的に実行します。Nexim DBの有効ラインとLCUの `/LCUWeb/api/lines` を読み取り、実アプリのツリーのライン・装置・モジュールの名前と階層をFlaUIで照合します。`--ignore_machineType=true` で全機種を表示対象とします。チェックボックスの操作、バックアップ、転送は実行しません。既存のアプリが稼働中の場合は開始しません。

```powershell
dotnet run --project .\FlaUiSmoke\FlaUiSmoke.csproj -- --actual-tree `
  .\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.exe `
  .\WpfApp1_cmd\Properties\launchSettings.json `
  C:\Temp\gui-tree-test-new.log
```

ログは既存でないパスを指定してください。GUIの `--gui-log-file` は指定されたファイルを新規作成し、既存ファイルを上書きしません。未指定時の通常の日次ログの動作は変わりません。テストログには接続先などの情報が含まれます。DBやLCUが取得できない場合、または表示が一致しない場合は成功になりません。検査プロセスが起動したアプリだけを終了します。DB接続情報は指定した起動プロファイルを読み込んでアプリに渡すため、実行中のプロセスのコマンドラインを参照できる利用者から見える可能性があります。

`--actual-modules` は、上記のツリー検査に続いて `LINE-1 / Machine_1` の4モジュールを開き、装置からの情報取得とユニット一覧の表示を確認します。装置一覧の ALL 選択・解除、1モジュールの選択解除、ツリーとの状態一致も検査します。`--ignore_version=true` と `--ignore_machineType=true` を指定し、通常のユーザーモードで実行します。ユニットの値を独立した期待値と照合する検査ではありません。

```powershell
dotnet run --project .\FlaUiSmoke\FlaUiSmoke.csproj -- --actual-modules `
  .\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.exe `
  .\WpfApp1_cmd\Properties\launchSettings.json `
  C:\Temp\gui-module-test-new.log
```

実行には、アプリから読み込める場所または `PATH` に x64 の `mcAccount.dll` が必要です。装置の情報取得はロック・解除を含むコマンドを送り、LCU上に一時ファイルを作成・削除します。PC側の一時ファイルはログと同じ親フォルダーの専用ディレクトリに隔離します。失敗時は調査用に残し、そのパスを表示します。転送・バックアップは行いません。実行中はマウスとキーボードを操作しないでください。

`--actual-units` は同じ4モジュールを管理者モードで開き、装置からの `UpdateCommon.inf` 取得成功を確認します。各モジュールで、ユニット・グループ・ALL・ツリーの選択／解除および部分選択の連携を検査します。`--ignore_version=true` と `--ignore_machineType=true` を指定します。選択可能なユニットが必要で、同じグループに2個以上なければグループの部分選択検査はスキップと表示します。実機への操作と実行上の注意は `--actual-modules` と同じです。

```powershell
dotnet run --project .\FlaUiSmoke\FlaUiSmoke.csproj -- --actual-units `
  .\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.exe `
  .\WpfApp1_cmd\Properties\launchSettings.json `
  C:\Temp\gui-unit-test-new.log
```

`-Scenario Parents`（直接実行では `--actual-parents`）は、代表対象 `LINE-1 / Machine_1 / 1-L` の情報を取得し、装置・ラインのツリーを直接選択／解除してユニット一覧に反映されることを確認します。また、装置一覧の表示中にモジュール・装置・ラインのツリーを操作し、一覧の各モジュールとALLの状態を確認します。管理者モード、`--ignore_version=true`、`--ignore_machineType=true` で実行します。ラインの操作は同じラインの他の装置の画面上の選択状態にも伝播しますが、情報取得対象は1-Lだけです。他装置の詳細な選択状態は検査しません。

`--actual-options` は同じ4モジュールについて、`ignore_unit` と `ignore_version` の true／false の4組み合わせをそれぞれ起動して比較します。各条件で ALL・ユニットとグループ・ツリーの選択連携を確認し、条件間の一覧・選択可能状態の差を照合します。実際の装置データに差を確認できるユニットがない場合は `INCONCLUSIVE` と表示し、終了コード3を返します。指定したログ名に条件別の接尾辞を付けた4ファイルを新規作成するため、すべて未使用である必要があります。実機への操作と実行上の注意は `--actual-modules` と同じです。

```powershell
dotnet run --project .\FlaUiSmoke\FlaUiSmoke.csproj -- --actual-options `
  .\WpfApp1_cmd\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.exe `
  .\WpfApp1_cmd\Properties\launchSettings.json `
  C:\Temp\gui-options-test-new.log
```

`GuiAutomationSmokeTests` は、同じ `LogListBox` をテスト用ウィンドウに表示し、WPFの AutomationPeer からログ行の名前を読み取り、SelectionItem パターンで選択した結果を確認します。こちらは外部クライアントを使わない単体テストです。

対話可能なWindowsデスクトップで、Visual StudioのC++ビルドツールと.NET 9を用意し、`WPF_react` フォルダーから実行します。通常のテスト実行ではスキップされます。

```powershell
& 'C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe' `
  .\WpfApp1_cmd.Tests\WpfApp1_cmd.Tests.csproj /t:Build /p:Configuration=Debug /p:Platform=x64
$env:RUN_GUI_AUTOMATION = '1'
dotnet vstest .\WpfApp1_cmd.Tests\bin\x64\Debug\net9.0-windows8.0\WpfApp1_cmd.Tests.dll `
  '--TestCaseFilter:FullyQualifiedName~GuiAutomationSmokeTests'
Remove-Item Env:\RUN_GUI_AUTOMATION
```

MSBuildのパスはVisual Studioのインストール先に合わせて変更してください。

## 目的

WPFの画面から更新対象を選択し、更新データとターゲット側の `UpdateCommon.inf` をもとに、LCUおよび配下の装置・モジュールへファイルを配布するアプリケーションです。更新前に既存ファイルをツール側へバックアップし、転送結果や検査結果を画面・ログに記録します。

既定ではSFTP接続を試し、接続に失敗したLCUではFTPへフォールバックします。アプリ起動時に `--ftp` を指定すると、SFTPを使用せずFTPで接続します。

## システム構成

```mermaid
flowchart LR
    Operator["利用者"]
    subgraph App["WPF_react / WpfApp1_cmd"]
        View["WPF View<br/>MainWindow・各画面"]
        VM["MainWindowViewModel<br/>画面状態・コマンド・処理フロー"]
        Services["Services<br/>取得・判定・転送・バックアップ"]
        Models["Models / DTO<br/>ターゲット・選択状態・処理結果"]
        Config["config.yaml・起動オプション"]
        View --> VM
        VM --> Services
        VM <--> Models
        Config --> VM
        Config --> Services
    end
    subgraph LcuLibrary["WPF_LcuCtrlLib"]
        TransferAbstraction["IFileTransferClient / Session"]
        ApiAbstraction["ILcuWebApiClient"]
        FtpImpl["FluentFTP実装"]
        TransferAbstraction --> FtpImpl
    end
    Account["mcAccount<br/>アカウント・接続設定"]
    LCU["LCU<br/>Web API・FTP"]
    Machines["LCU配下の装置・モジュール<br/>FTP転送先"]
    Oracle["Oracle DB<br/>Neximのライン・コンピューター情報"]
    External["LCU_dllsなどの外部DLL"]
    Operator --> View
    Services --> Oracle
    Services --> Account
    Account --> External
    Services --> ApiAbstraction
    ApiAbstraction --> LCU
    Services --> TransferAbstraction
    FtpImpl --> LCU
    LCU --> Machines
```

### 主な構成要素

| 要素 | 主な責務 |
|---|---|
| `WpfApp1_cmd` | WPF画面、ViewModel、アプリケーションの処理フロー |
| `MainWindowViewModel` | コマンド受付、画面状態・選択状態の反映、ダイアログ／進捗表示、サービス呼出しの調整 |
| `Services` | データ取得、入力・選択の処理、バックアップ、転送、検査、結果・診断文の生成 |
| `Models` | LCU／装置／モジュール／ユニットなどの画面・業務データ |
| `WpfLcuCtrlLib` | ファイル転送とLCU Web APIの抽象化。現在のファイル転送実装はFluentFTP |
| `OracleNeximLcuRepository` | Oracleから有効なラインとLCUコンピューター情報を取得 |
| `mcAccount`・外部DLL | アカウント情報や既存のLCU連携機能を提供 |

### 転送ファイルの参照パス

`--ignore_unit=false` では、装置側 INF に未登録のメンバーだけを転送対象外とします。同じグループの登録済みメンバーには通常の更新条件を適用します。

GUI のユニット一覧では、グループ未登録のユニットを `Unknown` にまとめます。`--ignore_unit=false` では表示のみで、選択・転送はできません。`true` の場合はユニットごとに更新条件を判定し、別の `Unknown` メンバーが未選択でも選択可能なユニットには影響しません。GUI なしの転送計画に `Unknown` が出るのは `true` の場合だけです。

`--ignore_unit` の既定値は `false` です。更新データ側の `UpdateCommon.inf` にのみ定義されているユニットは、現在バージョンを「未インストール」として一覧表示します。`false` では選択・転送不可、`true` では通常のサポート・属性・更新ファイルの確認を満たす場合に転送可能です。転送成功した未インストールユニットのみ、装置へ戻す `UpdateCommon.inf` に属性・バージョン・参照パスを追加します。起動引数で明示した値は設定ファイルより優先されます。

転送元ファイルと装置への配置先は、アップデートデータ側の `UpdateCommon.inf` の `Path`／`FuserPath` を使用します。装置側から取得した定義は現在バージョンとバックアップに使用し、転送成功したユニットだけ、装置へ戻す定義のバージョンと参照パスを更新します。未転送・転送失敗ユニットのパスは変更しません。

転送後のINF検査ではGUI版・GUIなし版とも、転送前に取得した装置INFの全セクションを基準にし、転送成功ユニットのみ新バージョンに置き換えて照合します。新規の成功ユニットも検査し、元から存在した未選択ユニットを含む期待セクションの欠落やバージョン不一致は失敗です。GUI版で検査を有効にした場合、装置INFを取得できなければ転送を開始しません。

コンテナ環境の代表1モジュールで、異なる内容・バージョンの2ファイルをGUI版とGUIなし版からそれぞれ転送し、バックアップ、装置ファイル、INFを比較しました。両版の結果は日時を除き一致しました。これは全ユニットや実装置での動作を保証するものではありません。

### 下部ステータスバー

`MainWindow` の下部には、処理状態、選択中のLCU／装置／モジュール、転送対象ユニット数、アップデートデータのフォルダを表示します。長い選択名・フォルダ名は省略表示し、ツールチップで全体を確認できます。

`StatusBarViewModel` はツリーの追加・削除とチェック状態の変更を購読して対象数を更新します。サポート外、アップデート禁止、更新ファイル無しのユニットは対象数に含めません。処理状態は取得・バックアップ・転送のスコープに連動し、処理終了・キャンセル・例外時に元の状態へ戻ります。

装置一覧の全選択表示は、ユニット情報の取得有無によらず、モジュールの現在のチェック状態を集計します。画面の初期化・再表示ではチェック状態を書き戻さず、全選択チェックボックスの操作時だけ配下へ反映します。

モジュールの右クリックメニュー「ユニット情報の取得」は装置から情報を再取得し、保持データとユニット一覧を更新します。同名ユニットのチェック状態は再読み込み前の状態を維持します。ただし、再取得後にサポート外・アップデート禁止・更新ファイル無しとなったユニットは選択解除します。新規ユニットは通常の一覧生成時の選択ルールに従います。

ライン（LCU）の右クリックメニュー「ライン情報取得」は、そのラインのみを再取得します。成功時に配下の装置・モジュールと画面キャッシュを置き換え、チェック状態は初回取得時のルールで初期化します。取得済みのユニット情報は破棄し、次のモジュール操作で取得します。他ラインは変更せず、取得失敗時は既存のツリーと画面を保持します。

転送ボタンは、既存の実行可否フラグに加え、転送可能なユニットまたはユニット情報未取得の選択済みモジュールが存在する場合のみ有効になります。右下のリサイズグリップでサイズ変更が可能です。Windows 11以降ではDWMによるウインドウの角丸を指定し、古いWindowsでは既存の枠を維持します。

右上の閉じるボタンは「終了」と同じコマンドを実行し、確認をキャンセルした場合はウインドウを閉じません。転送中・終了確認中は両ボタンを無効化し、終了確認と後始末が完了してからウインドウを閉じます。

### LCUの接続確認・更新準備サービス

LCU関連の処理は、実行と結果表示・診断文の生成を役割ごとにまとめています。

| サービス | 主な責務 |
|---|---|
| `LcuNetworkCheckService` | Pingとバージョンによる接続確認、接続確認ダイアログの生成 |
| `LcuInformationService` | FTPアカウント・バージョン・Dドライブ空き容量の取得、容量確認ダイアログの生成 |
| `LcuUpdatePreparationService` | 更新前の接続・情報・必要容量の確認、画面反映アクションと診断文の生成 |

Pingの再試行・キャンセルは`LcuReachabilityService`、LCU API呼出しは`LcuCtrlInformationGateway`に分離しています。取得順序、FTPアカウント設定済みの場合の省略、エラー表示と容量不足時の継続可否は統合前と同じです。

### LCUのライン情報・ツリー構築サービス

| サービス | 主な責務 |
|---|---|
| `LcuLineInfoService` | ライン情報の取得・XML応答解析、LCUの順次読込、進捗・結果・診断文の生成 |
| `LcuLineTreeService` | 対応機種に応じたツリー計画、選択数と三状態選択の集計、読込完了時の状態決定 |
| `LcuLineTreeItemBuilder` | 計画をWPFの装置・ベース・モジュールへ反映し、親子関係とIPアドレスを設定 |

通信窓口は`LcuCtrlLineInfoGateway`に残し、画面依存の項目構築と画面に依存しない判定を分離しています。HTTP例外時に次のLCUへ継続する動作、キャンセル時の中断、非対応機種の扱いと選択状態は維持しています。

## メイン画面のサイズ調整

メインウィンドウはサイズ変更に対応しています。左のツリーと右の表示領域の境界、および右の一覧（VersionListなど）とExecution Logの境界は、分割バーのドラッグで調整できます。各領域は変更後の比率に応じてウィンドウのサイズ変更に追従します。一覧とログは領域内でスクロールし、転送・終了ボタンは下端の独立した領域に表示します。

Execution Logの縦スクロールバーは、ログの行数や領域の高さにかかわらず常時表示します。
ログ領域の右クリックメニューにはコピー・すべて選択・クリアを用意しています。行単位で選択し、Ctrl+Cでコピー、Ctrl+Aですべて選択できます。コピーは選択順ではなくログの記録順です。クリアは画面用の保持データのみを消去し、ログファイルは削除しません。以後のログは引き続き表示されます。

ログは`LogLineCollection`で各行の文字列を保持し、`LogListBox`の`VirtualizingStackPanel`（Recycling）で表示範囲付近の行だけを`TextBlock`として描画します。全文字列の連結や`FlowDocument`の再構築は行いません。保持行数に上限はなく、クリアするまでは先頭までスクロールできます。文字列自体のメモリ使用量はログ量に応じて増加します。エラー・警告・成功の配色は既存と同じで、テーマ変更も反映します。末尾を表示中は追加ログへ追従しますが、過去のログを確認中は勝手に末尾へ移動しません。末尾への移動要求はDispatcherでまとめます。

通信ログはFTPを`[FTP]`、SFTPを`[SFTP]`、HTTPを`[LCU]`として記録します。FTPとSFTPのログは共通の「FTP/SFTP」フィルターで表示します。既知の通信種別に該当しないメッセージは`[INFO]`として記録します。

ファイルへの実行ログ（デスクトップの`UnitTransferResult\Update_yyyyMMdd.txt`）と`Debug.WriteLine`、通信ログのDispatcher経由の出力は変更していません。転送結果画面には保持した各行を直接渡し、全文字列への再結合は行いません。

### カラーテーマ

「設定 → カラーテーマ」でライト／ダーク／システムを選択できます。初期値はシステムです。システム選択時はWindowsの「既定のアプリモード」に追従し、起動中の設定変更も反映します。選択はユーザーごとの`%LOCALAPPDATA%\Fuji\UnitSoftTransferTool\theme.txt`に保存します。読み込み・保存に失敗した場合はエラーを表示します。

テーマ変更はMahAppsとMaterial Designの両方に適用し、既存ログの文字・背景・エラー／警告／成功の配色も即時更新します。ログのスクロール位置や内容はテーマ変更では初期化しません。

Material Designのパレット定義は`App.xaml`の`MahAppsBundledTheme`に一本化しています。`BundledTheme`を重ねて登録すると、変更されていない側のリソースが優先され、ツリー・一覧・メニューの背景色や文字色が選択したテーマと一致しなくなるため、追加しないでください。

ツールチップは共通スタイルでテーマの背景色と文字色を組にして指定し、通常の説明とツリーの詳細表示で配色を統一しています。

各一覧ではマウスを乗せた行を青系の背景で強調し、選択行はより強い背景色と左端のラインで区別します。選択表示はマウスを重ねても、フォーカスが外れても維持します。配色はライト／ダークに合わせ、状態を示す文字色やチェックボックスの選択動作は変更しません。

交互行の背景は共通の行スタイルの`AlternationIndex`で設定し、選択・マウス強調・交互色の順に優先します。各一覧で`AlternatingRowBackground`を指定すると交互行の強調表示を上書きするため、個別には指定しません。通常行と交互行の背景コントラストは両テーマで1.3:1以上を確保しています。

## 起動からライン表示まで

```mermaid
sequenceDiagram
    actor User as 利用者
    participant View as MainWindow
    participant VM as MainWindowViewModel
    participant Config as Config / 起動オプション
    participant Update as 更新データサービス
    participant Oracle as OracleNeximLcuRepository
    participant LCU as LCU Web API
    participant Tree as LCUラインツリー構築

    User->>View: アプリを起動
    View->>VM: Loadedコマンド
    VM->>VM: 起動ログを開始
    VM->>Config: config.yaml・オプションを読み込む
    VM->>Update: 更新データとUpdateCommon.infを準備
    Update-->>VM: データ・パスグループ・読込結果
    VM->>Oracle: 有効なライン／LCU情報を取得
    Oracle-->>VM: ライン・コンピューター情報
    loop LCUごと
        VM->>LCU: ライン配下の装置情報を取得
        LCU-->>VM: ライン情報
        VM->>Tree: 対象機種を考慮してツリー計画を作成
        Tree-->>VM: ツリー情報・選択状態
    end
    VM-->>View: LCU／装置／モジュールの表示状態を反映
```

更新データの準備では、指定フォルダーやアーカイブを確認し、`UpdateCommon.inf` を読み込みます。アーカイブが存在する場合は容量を確認して展開し、設定されたユニット連携情報とともにパスグループを構成します。
起動時の更新情報一覧には、ディレクトリを除く `UpdateCommon.inf` のファイル定義を、実ファイルが未配置の場合も含めて表示します。転送用のパスグループには、実在するファイルだけが含まれます。

ユニット一覧作成時、更新データ側にのみ存在し装置側の定義に無い項目は `[INFO] ...=skip (not in machine UpdateCommon.inf; not required)`、同一バージョンによる除外は `[INFO] ...=sameVersion` と記録します。転送後のINF検証では、検証対象一覧に無いセクションを `[INFO] ...=skip (not in inspection targets)` とし、装置側に無い項目とは区別します。一致したバージョンは `[INFO] ...=sameVersion`、実際のバージョン不一致や取得失敗は従来どおりエラーとして記録します。

転送後のINF検証に使用する期待値は、画面の現在バージョンとは別に保持します。グループ転送に成功し、INFのバージョン更新対象になった項目だけ更新後バージョンへ切り替えます。未選択・転送失敗・パス不一致の項目は元のバージョンで検証します。

各モジュールの転送直前に、必要なファイルのみFTPの `/MCFiles` 配下へアップロードします。LCU単位の事前一括アップロードは行いません。モジュールの転送・INF配置と、有効な場合の検査が成功した後、過去の残存分も含め `/MCFiles` 配下の全ファイル・フォルダを削除します。後続モジュールで必要な共有ファイルは転送直前に再アップロードします。`/MCFiles` 自体と、その外側のファイルは残します。削除後に一覧を再取得して空になったことを確認します。転送失敗・中断・検査NGの場合は削除せず、その理由をログに記録します。消去失敗は `[ERROR]` とし処理全体を失敗扱いにします。

## 更新・バックアップの流れ

```mermaid
flowchart TD
    Start["利用者が更新対象を選択"]
    Validate["転送前検査<br/>選択対象・バックアップ先"]
    Confirm["転送開始を確認"]
    Backup{"バックアップ先が<br/>指定されているか"}
    Snapshot["選択対象の既存ファイルを<br/>ツール側へバックアップ"]
    BackupOK{"バックアップ成功か"}
    Prepare["選択状態から転送作業を作成"]
    UploadLcu["対象モジュールの更新ファイルをLCUへFTP転送"]
    TransferModules["LCUから装置・モジュールへ転送"]
    UpdateInfo["必要に応じてUpdateCommon.infを更新"]
    Inspect["設定時は転送結果を検査"]
    ModuleOK{"モジュール転送・検査は成功か"}
    Cleanup["使用ファイルと空フォルダをLCUから削除"]
    MoreModules{"次の対象モジュールがあるか"}
    Result["成功・失敗数を表示<br/>結果画面・ログ"]
    Cancel["キャンセル／失敗を表示して終了"]

    Start --> Validate --> Confirm --> Backup
    Backup -->|指定なし| Prepare
    Backup -->|指定あり| Snapshot --> BackupOK
    BackupOK -->|成功| Prepare
    BackupOK -->|失敗・キャンセル| Cancel
    Prepare --> UploadLcu --> TransferModules --> UpdateInfo --> Inspect --> ModuleOK
    ModuleOK -->|失敗| Cancel
    ModuleOK -->|成功| Cleanup --> MoreModules
    MoreModules -->|あり| UploadLcu
    MoreModules -->|なし| Result
```

### 処理上のポイント

- 転送前の検査で、対象が選択されていることを確認します。
- 装置・モジュールの一部選択（`null`）は、LCUへの送信対象作成と装置への転送の両方で対象に含めます。末端ユニットはチェック済み（`true`）だけを対象にします。
- `--backup` 未指定（空文字・空白のみを含む）の場合は、バックアップ処理とその進捗表示をスキップして更新転送へ進みます。
- バックアップが指定されている場合は、成功したときだけ後続の更新転送へ進みます。
- バックアップは今回装置へ転送するファイルと一致する装置側の `Path`／`FuserPath` のみを対象とし、保存する `UpdateCommon.inf` も該当セクションと該当パスだけに絞ります。
- 更新データはLCUへ転送した後、LCUを介して装置・モジュールへ配布します。
- モジュール単位の処理で、必要に応じて `UpdateCommon.inf` のバージョン情報を更新します。
- 転送済みファイルとINFのパスは区切り文字・先頭の区切り・大文字小文字を正規化して比較します。INFの装置送信に失敗した場合はエラーコードとログへ反映します。
- 仮想LCUの`PostMCFile`は、APIの`lcuPath`にある先頭の`MCFiles`を既存のステージングルートと重複させずに解決します。アプリから実LCUへ送るAPIパスの仕様は変更しません。
- 検査オプションが有効な場合、転送ファイルや `UpdateCommon.inf` を検査して診断ログに出します。
- 転送のキャンセル、進捗、ダイアログ、画面状態の反映はViewModelとUIが連携して扱います。

## 主なサービス群

| 領域 | 主なサービス／型 |
|---|---|
| DB・LCU情報 | `OracleNeximLcuRepository`、`NeximLcuDirectoryService`、`LcuLineInfoService`、`LcuLineTreeService`、`LcuLineTreeItemBuilder` |
| 更新データ | `UpdateDataSourceService`、`PeripheralArchivePreparationService`、`UpdateDataLoadService`、`UpdateCommonInfoReader`、`UpdatePathGroupBuilder` |
| 選択・準備 | `TransferSelectionTreeBuilder`、`TransferPreflightValidator`、`SelectedModulePreparationService`、`UnitVersionPreparationService` |
| バックアップ | `ModuleBackupSelectionBuilder`、`ModuleBackupPlanBuilder`、`ModuleBackupBatchService`、`BackupDataSelectionService` |
| 転送 | `LcuUnitFileUploadService`、`ModuleUpdateTransferService`、`ModuleFileTransferBatchService`、`PostMcFileTransferService` |
| 更新情報・検査 | `UpdateCommonDeploymentService`、`ModuleUpdateStateService`、`ModuleFileInspectionService`、`ModuleTransferInspectionService` |
| 結果・診断 | 各種 `*Presenter`、`*DiagnosticService`、`TransferProgressCalculator` |

サービスはデータ取得・処理・結果表現の分離を進めています。一方で、ViewModelがUIイベントの受付と処理フローの調整を担う構造は維持されています。

## 外部接続と責務境界

- **Oracle DB**：Neximのライン・コンピューター情報を取得します。
- **LCU Web API**：LCU配下のライン／装置情報やLCU状態を取得します。
- **FTP／SFTP**：更新データのLCUへの配置、LCUとのファイル取得・転送に使用します。既定ではLCU Web APIから取得した秘密鍵でSFTP接続を試し、失敗時はFTPアカウントを取得してFTPへ切り替えます。同一ホストでは、その後の接続もFTPを使用します。`--ftp` 指定時はSFTPを使用しません。具体的なサーバー側動作はLCU／装置環境に依存します。
- **アカウント連携**：`mcAccount` と外部DLLを介して接続用情報を扱います。認証情報は本書には記載しません。

`WpfLcuCtrlLib` の `IFileTransferClient` と `IFileTransferSession` が転送の抽象境界です。FTPとSFTPの実装はこの境界を共有し、起動オプションで選択します。SFTP選択時は接続失敗後に同じ境界でFTPへフォールバックします。

FTPでファイルを取得する際は、ローカルの既存ファイルを上書きします。再開モードでは、一時保存先に残った同サイズの `UpdateCommon.inf` が取得スキップとなり、装置側情報の読込失敗から現バージョンが `Undefined` になるため、サイズによる省略・途中再開は行いません。バックアップ・検査用ファイルも同じ取得処理を使用します。

## 現状と今後の整理課題

- `MainWindowViewModel` は依然として画面状態の管理だけでなく、起動・バックアップ・転送・ツリー操作のフローを調整しています。
- DTO、サービス、Presenterへの分離は進行中ですが、ツリーのObservable状態から処理用スナップショットを作る箇所や、準備結果を画面モデルへ反映する箇所はViewModelに残っています。
- 実機のLCU／外部DLLを使用した一連の接続・バックアップ・更新検証は別途必要です。
- 実機LCUを用いたSFTP接続・転送の運用確認は別途必要です。
