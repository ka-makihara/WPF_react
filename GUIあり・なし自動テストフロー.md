# GUIなし・GUIあり自動テストの流れ

## 1. 実転送テストの流れ

```mermaid
flowchart TD
    Start["テスト準備<br/>装置データを保存・更新データを準備"]
    Start --> GUI
    Start --> CLI

    subgraph GUI["GUIあり自動テスト"]
        G1["FlaUIでGUIを操作<br/>モジュール・ユニットを選択"]
        G2["転送開始を承認"]
        G3["GUIの全体制御"]
        G1 --> G2 --> G3
    end

    subgraph CLI["GUIなし自動テスト"]
        C1["スクリプトからGUIなし版を起動"]
        C2["対象・更新条件を指定"]
        C3["GUIなし版の全体制御"]
        C1 --> C2 --> C3
    end

    G3 --> S
    C3 --> S

    subgraph S["両版で使用する共通Service"]
        S1["バックアップ<br/>ModuleBackupService"]
        S2["転送準備・実行<br/>ModuleUpdateService"]
        S3["LCUへのファイル配置<br/>LcuFolderUploadService"]
        S4["WebAPIによる装置への転送<br/>PostMcFileTransferService"]
        S5["転送ファイル検査<br/>ModuleTransferInspectionService"]
        S6["装置INF更新・検査<br/>UpdateCommonService"]
    end

    S --> Result["装置ファイル・INF・バックアップを検証"]
    Result --> Restore["装置データを復元し<br/>元の状態とハッシュ比較"]
```

GUIあり・なしでは、**入力と全体制御は異なります**が、バックアップ・転送・検査の主要処理は共通Serviceを使用します。

## 2. 同じ結果になることの確認方法

```mermaid
flowchart TD
    A["同じ更新データ・選択対象を準備"] --> B["装置の初期状態を保存"]
    B --> C["GUIありで実転送"]
    C --> D["装置・バックアップの結果を保存"]
    D --> E["装置を初期状態に復元"]
    E --> F["GUIなしで実転送"]
    F --> G["装置・バックアップの結果を保存"]
    G --> H["装置を初期状態に復元"]
    H --> I{"両結果を比較"}

    I --> J["装置全ファイルの内容"]
    I --> K["装置のUpdateCommon.inf"]
    I --> L["バックアップファイル"]
    I --> M["バックアップのUpdateCommon.inf"]

    J --> N["一致なら合格"]
    K --> N
    L --> N
    M --> N
```

比較では、**INFの日時だけを除外**し、ファイル内容とINFの内容を照合します。[比較スクリプト](./Run-LiveComparison.ps1)による代表1モジュール・2ファイルの実転送では、両版の結果が一致しました。

**注意：** 共通Serviceの使用だけで、すべての条件で結果が同じとは証明できません。GUI側とGUIなし側の対象選択・全体制御は別のため、同一入力での実比較も必要です。仮想`.bin`を使った10装置の条件別検査は、現在はGUIなし版で実施しています。
