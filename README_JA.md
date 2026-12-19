<div align="center">

# OmniDownloader

<p>
<a href="README.md">English</a> •
<a href="README_ZH.md">简体中文</a> •
<a href="README_ZH_TW.md">繁體中文</a> •
<a href="README_JA.md">日本語</a>
</p>

[![Release](https://img.shields.io/github/v/release/baishu136/OmniDownloader?color=blue&label=Release)](https://github.com/baishu136/OmniDownloader/releases)
[![Android](https://img.shields.io/badge/Android-Jetpack%20Compose-green.svg)](app)
[![iOS](https://img.shields.io/badge/iOS-SwiftUI%20Native-orange.svg)](OmniDownloader-iOS)
[![Windows](https://img.shields.io/badge/Windows-WinUI%203%20%2B%20Web-blue.svg)](windows)
[![License](https://img.shields.io/badge/License-MIT-orange.svg)](LICENSE)

<p align="center">
<img src="docs/images/screenshot.jpg" alt="OmniDownloader スクリーンショット" />
</p>

<p align="center">
<img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows ダウンロードルール画面" />
</p>

</div>

## 機能概要

**OmniDownloader** は、便利で網羅的なローカルダウンロード機能と快適なネイティブクライアント体験を目指して開発された、クロスプラットフォーム対応のストリーミングメディアダウンローダーです。**Android・iOS・Windows** にネイティブ対応しており、**macOS** 版が必要な場合はリポジトリのソースコードからご自身でビルドできます。

* **マルチプラットフォーム解析・取得**：Bilibili（4K/1080P60 DASH・複数パート/プレイリスト）、Douyin、Kuaishou、Xiaohongshu、Weibo、Heybox、YouTube、TikTok、X (Twitter)、Instagram、Facebook、Pixiv（うごイラ・作者ページ一括画像取得対応）、Reddit、Pinterest にネイティブ対応。Windows / Android では `yt-dlp` を内蔵して 1,600+ サイトをカバーし、内蔵ブラウザでのメディアキャプチャや中継サイトにも対応しています。

* **柔軟な書き出し・変換**：`MP4` 映像＋音声ロスレス結合、映像のみ書き出し、音声抽出（`MP3` / `M4A` / `FLAC` / `OPUS`）、`GIF` ↔ `MP4` 双方向 FFmpeg 変換、HDR ストリーム表示、原画・高画質サムネイル保存、画像ギャラリーの ZIP 圧縮に対応。

* **一括キューとダウンロードルール**：複数 URL / TXT インポート、重複排除、コレクション進捗カードに対応。Windows 版にはプラットフォーム・URL・タイトル/投稿者キーワード・再生時間で自動ダウンロード、画質フォールバック、重複処理、カテゴリ別フォルダ保存を行うルールエンジンを搭載。

* **セッション分離とローカル保護**：プラットフォーム別の隔離ブラウザログインおよび Netscape 形式 `cookies.txt` インポートに対応し、認証情報は OS レベルで暗号化保存（Windows DPAPI / Android Keystore AES-GCM / iOS キーチェーン）。HTTP/HTTPS/SOCKS5 プロキシおよび 4 言語 UI（日本語・English・简体中文・繁體中文）に対応。

## ダウンロードと対応 OS

* **GitHub 公式リリースページ**：[https://github.com/baishu136/OmniDownloader/releases/latest](https://github.com/baishu136/OmniDownloader/releases/latest)

* **Windows x64 ポータブル版** [OmniDownloader 1.0.0](https://github.com/baishu136/OmniDownloader/releases/tag/v1.0.0)

* **Android 最新 APK**：[OmniDownloader_LATEST.apk](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)

* **完全ソースアーカイブ**：[OmniDownloader_Source_LATEST.zip](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

| プラットフォーム | システム要件 | 入手方法・備考 | 
| ----- | ----- | ----- | 
| **Android** | Android 8.0 以上 | 最新 APK をダウンロードしてインストール | 
| **Windows** | Windows 10 / 11（64 ビット） | Latest Release からポータブル版を入手し展開して実行（[Windows ドキュメント](windows/README.md)） | 
| **iOS** | iOS 15.0 以上 | 自己署名またはサイドロードが必要（[iOS ビルド＆サイドロードガイド](OmniDownloader-iOS/README_IOS.md)） | 
| **Web（1.7.65 以下）** | 付属サービス経由でブラウザから利用 | Windows 同梱版または単体版、既定で `127.0.0.1:58000` で待機 | 

## よくある質問（FAQ）

### クイックトラブルシューティング

解析失敗、ダウンロード異常、起動不具合などが発生した場合は、まず以下をお試しください：

1. OmniDownloader を最新バージョンへ更新する。

2. `yt-dlp` などのダウンロードコンポーネントを確認・更新する（クライアントが対応している場合）。

3. 元の URL が通常のブラウザで正常に再生・表示できるか確認する。

4. ネットワーク接続とプロキシ設定を確認する。

5. ログインが必要なプラットフォームでは Cookie の有効性を確認する。

6. デバイスの空き容量と保存先フォルダの書き込み権限を確認する。

7. アプリを再起動し、URL を再解析する。

解決しない場合は、完全なエラーログを保存してください。

<details>
<summary><strong>1. 解析・ダウンロード時の異常</strong></summary>

#### `Unsupported URL` と表示される

現在の解析器が対象 URL を認識・処理できません。

* 作品詳細ページの完全な URL を使用してください。

* 短縮リンクはブラウザで開き、リダイレクト後の URL をコピーしてください。

* 検索ページや非対応のプロフィール・まとめページの直接入力は避けてください。

* `yt-dlp` を更新してください。

* それでも解決しない場合は、URL とエラーログを添えて報告してください。

#### `No video formats found` と表示される

ダウンロード可能なメディア形式を取得できませんでした。主な原因はログイン必須、Cookie 期限切れ、プラットフォーム API 変更、地域・アカウント制限、処理未完了、コンポーネント非互換などです。

1. 元の動画がブラウザで再生できるか確認する。

2. `yt-dlp` を更新する。

3. プラットフォームに応じて再ログインまたは有効な Cookie をインポートする。

4. 対象プラットフォームへ正常にアクセスできるネットワークへ切り替える。

5. 同一プラットフォームの他の公開動画で試す（特定動画のみ失敗する場合は作品側の制限の可能性が高いです）。

#### `HTTP Error 403: Forbidden` と表示される

認証不備、IP 制限、一時メディア URL の期限切れ、またはプラットフォーム制限により拒否されました。

* 古いタスクの一時 URL を再試行せず、元リンクを再解析してください。

* コンポーネント更新および Cookie の有効性を確認してください。

* ブラウザと OmniDownloader で同じ安定したネットワーク環境を使用してください。

* 同時解析・同時ダウンロード数を下げてください。

#### `HTTP Error 429: Too Many Requests` と表示される

リクエスト過多によりレート制限がかかっています。

* バッチタスクを一時停止し、同時実行数を下げてください。

* 制限解除まで待ち、短時間での同一 URL 連続送信を避けてください。

#### `HTTP Error 404` または `410` と表示される

対象が削除済み、URL 失効、または非公開になっています。元リンクを再確認してください。

#### 解析は成功したがダウンロードに失敗する

解析とダウンロードは別フェーズのため、CDN 到達不可、メディア URL 期限切れ、権限変更、保存先書き込み不可、結合コンポーネント異常などで失敗することがあります。ネットワーク・権限・ログを確認のうえ再解析してください。

#### 進捗が 0% のまま進まない

接続確立、メディア取得、キュー待機、再接続中の可能性があります。ネットワーク確認、同時実行数の削減、帯域を占有する他アプリの停止、またはタスク取消後の再解析をお試しください。

#### ダウンロード速度が遅い

CDN・回線品質・プロキシノード・プラットフォーム側の帯域制限・同時実行数・ストレージ性能に左右されます。回線変更や同時数削減をお試しください。スレッド数を増やすと逆にレート制限を招く場合があります。

#### 中断後に再開できるか？

プラットフォーム、メディア種別、一時ファイルの有無、サーバーのレジューム対応に依存します。通常ファイルは再開できる場合がありますが、分割ストリーム・URL 失効・変換フェーズでは再ダウンロードが必要です。完了前に一時ファイルを手動削除しないでください。

#### アプリ更新後もダウンロードできない

アプリ本体と解析コンポーネントのバージョンは別です。`yt-dlp`・`yt-dlp-ejs`・`FFmpeg` も確認してください。プラットフォーム側の仕様変更直後は上流解析器やクライアントの対応待ちになることがあります。

</details>

<details>
<summary><strong>2. Cookie とログインセッション</strong></summary>

#### Cookie とは？

サイトのログイン状態や認証情報を保持するデータです。高画質・年齢制限・ログイン限定コンテンツの取得時に、対応する解析器が既存セッションを利用するために使われます。

#### Cookie が必要になりやすいプラットフォーム

| プラットフォーム | ログインが求められやすいケース | 
| ----- | ----- | 
| Bilibili | 高画質・高フレームレート・一部制限コンテンツ | 
| YouTube | Bot/本人確認・一部制限コンテンツ | 
| Instagram | ログイン確認・アクセス頻度制限 | 
| X / Twitter | アカウント確認・一部メディア | 
| TikTok | 一部コンテンツ・アクセス確認 | 
| Douyin | 一部 API・ログイン確認 | 
| Xiaohongshu | 一部投稿・API 確認 | 
| Kuaishou | 一部作品・アカウント確認 | 
| Facebook | ログイン限定コンテンツ | 
| Pixiv | 制限作品・ログイン限定コンテンツ | 

> すべてのプラットフォームや作品で Cookie が必須というわけではありません。

#### Cookie の設定方法

クライアントにより異なりますが、以下の方法に対応しています：

* クライアント内の隔離ログインウィンドウ（Windows 独立 Edge / WebView2、Android WebView、iOS WKWebView）からログインする。

* Netscape 形式の `cookies.txt` を手動インポートする。

* Bilibili 向けの QR ログインまたは `SESSDATA` クイック設定を使用する。

#### Cookie ファイルの形式は？

`cookies.txt` は標準の **Netscape Cookie 形式** である必要があります。JSON や HTML、拡張子だけ変更したテキストは利用できません。

#### ログイン済みなのにログインを求められる

セッション未保存、Cookie の失効・取り消し、不完全なエクスポート、別プラットフォームへの誤インポート、ログイン時とダウンロード時のネットワーク不一致、追加セキュリティ認証などが原因です。再ログインしてセッションを保存し、再解析してください。

#### Cookie が自動的に失効する理由

ログアウト、パスワード変更、端末・ネットワーク変化、有効期限切れ、セキュリティ検証の発生によりプラットフォーム側で無効化されることがあります。Cookie は永久ではありません。

</details>

<details>
<summary><strong>3. 画質・形式・メディア処理</strong></summary>

#### 1080P / 2K / 4K をダウンロードできない

プラットフォームが現在のセッションに提供しているストリームのみ取得可能です。元動画の解像度、変換仕様、アカウント権限、コーデック、API 仕様、解析器対応に依存します。有効なログイン状態で再解析して利用可能な形式を確認してください。

#### 公式アプリと表示される画質が異なる

公式アプリとサードパーティ解析器では使用する API・コーデック・権限が異なるため、公式アプリで表示される画質が必ず取得できるとは限りません。

#### OmniDownloader は自動で高画質化しますか？

元動画に存在しないディテールを生成することはありません。元画質を保つには、オリジナルストリームとロスレス結合を選択してください。

#### ダウンロードした動画に音声がない

映像のみモードを選択したか、音声結合に失敗しています。映像＋音声モードを選び、`FFmpeg` の状態を確認して再ダウンロードしてください。

#### 動画と音声が 2 つのファイルに分かれた

DASH などの分離ストリーム方式では、映像と音声を別々に取得して `FFmpeg` で結合します。2 ファイルが残った場合は結合時のエラーログを確認してください。

#### MP4 ファイルが再生できない

MP4 コンテナ内に HEVC や AV1 など端末非対応のコーデックが含まれているか、結合が未完了の可能性があります。対応プレーヤーを使用するか、必要に応じて H.264 + AAC へ変換してください。

#### FLAC で書き出してもロスレス音質にならない

もともと非可逆圧縮された音源を FLAC に変換しても、失われた音質は復元されません。

#### 変換した GIF のファイルサイズが大きい

GIF は現代の動画コーデックより圧縮効率が低いためです。解像度・フレームレート・長さ・色数を下げるか、対応環境では MP4 の利用をご検討ください。

#### ダウンロードした動画に透かし（ウォーターマーク）が残る

透かしなしダウンロードはプラットフォームが提供する透かしなしストリームに依存します。元映像に焼き込まれた透かしは通常のダウンロードでは除去できません。

#### HDR 動画の色がおかしい

プレーヤー・ディスプレイ・OS が対象 HDR 形式やトーンマッピングに対応していない可能性があります。HDR 対応環境で再生するか、SDR へ変換してください。

#### `Requested format is not available` と表示される

選択した形式が失効したか、現在のセッションでは利用できません。URL を再解析し、最新の形式一覧から選び直してください。

#### `FFmpeg not found` または結合失敗

`FFmpeg` が欠損していないか、セキュリティソフトに隔離されていないか、保存先に書き込み権限があるかを確認してください。

</details>

<details>
<summary><strong>4. ネットワークとプロキシ</strong></summary>

#### ブラウザでは再生できるのに OmniDownloader でダウンロードできない

ブラウザとダウンロードエンジンでプロキシ、DNS、ログインセッション、リクエスト方式、メディア CDN が異なっている可能性があります。アプリのプロキシ設定とプロキシソフトのルーティング対象を確認してください。

#### プロキシの設定方法

設定画面に正しいプロキシアドレスとポートを入力してください。HTTP プロキシ・SOCKS5 プロキシ・システムプロキシ・TUN モードを区別し、プロキシソフトの管理画面ポートを誤入力しないようご注意ください。

#### 一部地域のサイトは落ちるのに海外サイトが失敗する（またはその逆）

プラットフォームごとにサーバー・CDN・アクセス条件が異なります。対象サイトおよびメディア CDN へ現在のネットワーク/プロキシから到達できるか確認してください。

</details>

<details>
<summary><strong>5. クライアント動作トラブル（Android / Windows）</strong></summary>

#### 起動時に真っ白な画面になる（Android）

初回起動は正常でも再起動時に白画面になる端末があります。再起動および最新版への更新をお試しください。毎回データ消去が必要な場合は端末型番・OS バージョン・再現手順をご報告ください。

#### バックグラウンドでダウンロードが停止する / 画面ロック時に遅くなる（Android）

Android の省電力機能や Wi-Fi スリープ制限（vivo、iQOO、Xiaomi、OPPO など）が影響する場合があります。バッテリー最適化の除外、バックグラウンド実行および通知の許可を設定し、大容量ファイル取得中はタスクキルを避けてください。

#### ダウンロード中に端末が発熱・バッテリー消費する

高速通信、結合、特に高解像度変換や GIF 変換は負荷が高くなります。同時実行数を減らし、不要な再エンコードを避けてください。

#### ローカルサービスに接続できない（Windows）

Windows 版はローカルコアサービス経由で解析・ダウンロードを行います。起動失敗、ポート競合（既定 `127.0.0.1:58000`）、プロセス異常終了、コンポーネント欠損、ファイアウォール／ウイルス対策ソフトによる遮断が主な原因です。

1. OmniDownloader を完全終了し、タスクマネージャーに残留プロセスがないか確認する。

2. 再起動してローカルサービス設定とポートを確認する。

3. 必要に応じて公式配布アーカイブを再展開する。

#### 内蔵ブラウザが起動しない・真っ白になる（Windows）

内蔵補助ブラウザは `WebView2`、隔離ログインウィンドウは Microsoft Edge に依存します。`WebView2 Runtime` と Edge の導入、Windows Update、プロキシ適用、ファイル整合性を確認してください。

#### ウィンドウの透過背景が崩れる（Windows）

Windows バージョン、GPU ドライバ、システム透過設定、画面キャプチャ権限が影響します（非対応環境では自動フォールバックされます）。ドライバ更新、透過／権限設定の確認、材質切替、またはデフォルト／単色背景をお試しください。

#### ダウンロード済みファイルを削除・移動できない

ダウンロードエンジン、`FFmpeg`、内蔵／外部プレーヤー、エクスプローラーのプレビューがファイルを掴んでいる可能性があります。タスク停止やプレビュー終了後に操作してください。

#### アプリを更新すると既存ファイルは消えますか？

通常の更新で独立した保存先フォルダ内のダウンロード済みファイルが削除されることはありません。

</details>

<details>
<summary><strong>6. プラットフォーム固有の問題</strong></summary>

* **Bilibili**

  * **1080P60 / 1080P+ / 4K が選べない**：ログイン状態とアカウント権限を確認し、有効なセッションで再解析してください。

  * **コレクションや複数パートが不完全**：完全な動画ページ URL を使用し、パート選択設定を確認してください。

  * **サムネイルが該当パートと一致しない**：一時的に個別サムネイル保存を利用し、該当 URL をご報告ください。

  * **`api.bilibili.com` に接続できない**：ネットワーク・DNS・プロキシを確認してください。

* **YouTube**

  * **`Sign in to confirm you're not a bot`**：コンポーネントを更新し、正当なログインセッションとネットワークを確認して認証を完了してください。

  * **一部動画形式が取得できない**：`yt-dlp`、`yt-dlp-ejs`、JS ランタイム（Windows は内蔵 `Deno`、Android は内蔵 `QuickJS`）の整合性を確認してください。

  * **`PO Token` / `SABR` 関連の警告**：YouTube の認証・配信方式変更に伴うものです。コンポーネントを更新し、`yt-dlp` 公式案内を参照してください。

  * **ライブ配信をダウンロードできない**：配信状態と対応状況によります。アーカイブ公開後に再解析してください。

* **Douyin / Kuaishou / Xiaohongshu / TikTok**

  * **共有リンクを認識できない**：ブラウザで短縮リンクを開き、遷移後の完全 URL を貼り付けてください。

  * **最高画質を取得できない**：現在の解析方式に対して API が一部画質のみ返している場合があります。

  * **画像投稿が失敗・欠落する**：投稿形式、ログイン状態、API 変更による場合があります。更新後に再試行してください。

* **Instagram / Facebook / X**

  * **動画形式が見つからない**：公開設定、ログイン要否、Cookie の有効性を確認してください。

  * **同一プラットフォームで急に全滅する**：API 変更、認証強化、一時制限の可能性があります。解析コンポーネントを更新し、他の公開投稿で比較テストしてください。

  * **画像投稿の一部しか取れない**：投稿タイプにより異なる API が使われており、一部未対応の場合があります。

* **Pixiv**

  * **画像をダウンロードできない**：作品の閲覧可否とログインアカウントの権限を確認してください。

  * **うごイラを動画や GIF で保存できない**：フレーム配列とタイミング情報からの変換が必要です。クライアント対応と `FFmpeg` の動作を確認してください。

</details>

<details>
<summary><strong>7. ダウンロードコンポーネントと更新</strong></summary>

* **`yt-dlp` とは？**

  OmniDownloader が利用するオープンソースの解析・ダウンロードコンポーネントの 1 つです（一部サイトはクライアント独自のネイティブ解析を使用）。リポジトリ：[yt-dlp](https://github.com/yt-dlp/yt-dlp) · [yt-dlp-nightly-builds](https://github.com/yt-dlp/yt-dlp-nightly-builds)。

* **`FFmpeg` とは？**

  映像・音声結合、コンテナ変換、音声抽出、エンコード、GIF ↔ MP4 変換などを担います。リポジトリ：[FFmpeg](https://github.com/FFmpeg/FFmpeg)。

* **`Deno` / `QuickJS` とは？**

  JavaScript 実行環境（Windows は `Deno`、Android は `QuickJS` を内蔵）であり、`yt-dlp-ejs` と連携して YouTube などの JS チャレンジを処理します。単体のダウンローダーではありません。

* **`yt-dlp` Stable と Nightly の違い**

  | チャンネル | 特徴 | 
  | ----- | ----- | 
  | **Stable** | 安定性重視の公式リリース（クライアント内蔵更新の既定） | 
  | **Nightly** | 更新頻度が高く最新サイト修正が早い一方、不具合が入る可能性もある | 

* **`yt-dlp` を更新しても解決しないことがあるのはなぜ？**

  プラットフォームによっては専用解析器、セッション管理、結合処理、UI 側に原因があるためです。

</details>

<details>
<summary><strong>8. その他の質問</strong></summary>

* **対応一覧にあるプラットフォームでも失敗するのはなぜ？**

  すべての投稿形式・URL 形式・画質・アクセス条件を保証するものではなく、サイト側 API の変更により挙動が変わることがあります。

* **DRM 保護コンテンツには対応していますか？**

  いいえ。DRM の解除や回避には対応していません。正当な閲覧・保存権限のあるメディアの取得を目的としています。

* **ダウンロードは必ず第三者サーバーを経由しますか？**

  ローカル解析・ダウンロードは端末内で完結します。第三者の中継サービスやプロキシを明示的に有効化した場合のみ経由します。

* **有料ですか？**

  オープンソースプロジェクトであり、公式 GitHub リポジトリから無料で利用できます。ライセンスキーの購入は不要です（各動画サービスの有料会員費とは無関係です）。

* **すべてのウェブサイトに対応していますか？**

  いいえ。内蔵解析器、`yt-dlp` の対応状況、および対象サイトのアクセス条件に依存します。

</details>

## よくあるエラーと対処ガイド

<details>
<summary><strong>0. OmniDownloader 内蔵エラーコード</strong></summary>

| エラーコード | 意味 | 対処法 | 
| ----- | ----- | ----- | 
| `[AUTH_REQUIRED]` | ログインまたは認証が必要 | 対象プラットフォームにログインするか有効な Cookie をインポート | 
| `[COOKIE_INVALID]` | Cookie ファイルが無効・読込不可 | 標準 Netscape 形式か確認し、再ログインまたは再エクスポート | 
| `[CHALLENGE_REQUIRED]` | CAPTCHA / Bot 認証が発生 | 内蔵ブラウザまたは公式サイトで認証完了後に再試行 | 
| `[BROWSER_ASSIST_REQUIRED]` | 公開直リンクメディアなし | 内蔵補助ブラウザで対象を再生してキャプチャ | 
| `[MEDIA_ID_MISMATCH]` | 対象作品 ID と不一致 | おすすめ動画の誤取得を防止しました。URL 確認またはログイン後に再試行 | 
| `[MEDIA_UNCONFIRMED]` | 有効なメディアを取得できず | 再試行、セッション確認、または解析コンポーネント更新 | 
| `[PREVIEW_ONLY]` | 試聴版のみ取得 | 会員・有料特典の視聴権限を確認 | 
| `[ACCESS_DENIED]` | 現在のアカウントにアクセス権なし | 作品の公開範囲とログインアカウントを確認 | 
| `[QUALITY_UNAVAILABLE]` | 指定画質・コーデックが利用不可 | 再解析し、利用可能な形式から選択 | 
| `[SOURCE_EXPIRED]` | 一時メディア URL の期限切れ | URL を再解析して最新アドレスを取得 | 
| `[RATE_LIMITED]` | リクエスト過多による制限 | バッチ一時停止・同時数削減のうえ時間をおいて再試行 | 
| `[PROXY_ERROR]` | プロキシ接続・ハンドシェイク失敗 | プロキシ種別/ポートを確認（システム VPN 利用時は空欄可） | 
| `[NETWORK_ERROR]` | ネットワーク接続失敗 | 回線・DNS・ファイアウォールを確認 | 
| `[CONTENT_UNAVAILABLE]` | 削除・非公開・地域制限 | ブラウザで作品が閲覧可能か確認 | 
| `[NO_MEDIA]` | 対応する動画・音声ではない | 作品 URL を確認（画像投稿は画像書き出しを使用） | 
| `[EXTRACTOR_CHANGED]` | サイト構造・API 変更 | アプリおよび `yt-dlp` 更新、または Issue 報告 | 
| `[ENGINE_UNAVAILABLE]` | エンジンコンポーネント欠損・非互換 | 配布パッケージの整合性確認またはコンポーネント修復 | 
| `[POSTPROCESS_FAILED]` | 結合・変換に失敗 | FFmpeg と空き容量を確認し、詳細ログを参照 | 
| `[EXPORT_FAILED]` | ファイル書き出し失敗 | フォルダ権限・空き容量・パス長を確認し、保存先変更で再試行 | 

</details>

<details>
<summary><strong>1. ネットワーク接続系エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Connection timed out` | 接続タイムアウト | 回線・プロキシ・ファイアウォールを確認 | 
| `Read timed out` | サーバー応答タイムアウト | 回線変更・同時ダウンロード数削減 | 
| `Connection refused` | 接続拒否 | プロキシポート・ローカルサービスを確認 | 
| `Connection reset by peer` | リモート側で接続リセット | 回線安定性を確認し再解析 | 
| `RemoteDisconnected` | サーバーが早期切断 | リクエスト頻度を下げて再試行 | 
| `Network is unreachable` | ネットワーク到達不可 | 回線接続とプロキシ経路を確認 | 
| `Failed to establish a new connection` | 接続確立不可 | プロキシ・DNS・ファイアウォールを確認 | 
| `Failed to resolve hostname` | DNS 解決失敗 | DNS 設定を確認・変更 | 
| `getaddrinfo failed` | ドメイン解決失敗 | DNS とネットワーク設定を確認 | 
| `ProxyError` | プロキシ接続異常 | プロトコル・アドレス・ポートを確認 | 
| `SSLError` | SSL/TLS 接続異常 | システム時刻・証明書・プロキシを確認 | 
| `Certificate verify failed` | SSL 証明書検証失敗 | システム証明書更新・HTTPS 監視を確認 | 
| `IncompleteRead` | データ転送不完全 | 安定した回線で再ダウンロード | 
| `Unexpected EOF` | 予期せぬ転送終了 | 回線確認のうえ再解析・再ダウンロード | 

</details>

<details>
<summary><strong>2. HTTP ステータスコードエラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `HTTP Error 400` | リクエストパラメータ異常 | 解析コンポーネント更新・Cookie 形式確認 | 
| `HTTP Error 401` | 認証失敗 | 再ログインまたは有効な Cookie をインポート | 
| `HTTP Error 403` | アクセス拒否 | 権限・回線環境・メディア URL 有効性を確認 | 
| `HTTP Error 404` | リソースが存在しない | 元 URL を確認し再解析 | 
| `HTTP Error 410` | リソース削除済み | 対象が存続しているか確認 | 
| `HTTP Error 416` | 範囲指定が無効 | 再解析し必要に応じ再ダウンロード | 
| `HTTP Error 429` | リクエスト過多 | タスク停止・同時数削減・解除待機 | 
| `HTTP Error 451` | 法的理由により利用不可 | 地域・アクセス条件を確認 | 
| `HTTP Error 500` | サーバー内部エラー | 時間をおいて再試行 | 
| `HTTP Error 502` | ゲートウェイ異常 | プロキシまたは中継サービスを確認 | 
| `HTTP Error 503` | サービス一時停止 | プラットフォーム稼働状況を確認 | 
| `HTTP Error 504` | ゲートウェイタイムアウト | 回線変更・中継サービス確認 | 

</details>

<details>
<summary><strong>3. URL・メディア解析エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Unsupported URL` | 非対応の URL 形式 | 完全な作品 URL を使用し解析器を更新 | 
| `Invalid URL` | URL 無効・不完全 | 元リンクをコピーし直す | 
| `No video formats found` | 利用可能な形式なし | ログイン・回線・解析コンポーネントを確認 | 
| `No suitable extractor` | 適合する解析器なし | `yt-dlp` 更新・対応状況確認 | 
| `Unable to extract` | メディア情報抽出失敗 | コンポーネント更新・他リンクで検証 | 
| `Unable to extract initial data` | ページデータ抽出失敗 | ログイン状態・API 変更を確認 | 
| `Failed to parse JSON` | API 応答データ異常 | 回線・ログイン・解析器バージョンを確認 | 
| `JSONDecodeError` | JSON 解析不可 | 認証ページやエラーページが返っていないか確認 | 
| `Video unavailable` | 動画にアクセス不可 | 作品状態とアクセス権を確認 | 
| `Private video` | 非公開動画 | アカウントの閲覧権限を確認 | 
| `This video is not available` | コンテンツ利用不可 | 元作品とプラットフォーム制限を確認 | 
| `This live event has not started` | ライブ未開始 | 開始後またはアーカイブ化後に再解析 | 
| `Requested format is not available` | 指定画質・形式が利用不可 | 再解析し別の形式を選択 | 
| `No matching formats` | 条件一致する形式なし | 画質・コーデック制限を緩和 | 
| `DRM protected` | DRM 保護コンテンツ | 通常ダウンロードの対象外 | 

</details>

<details>
<summary><strong>4. Cookie・認証エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Login required` | ログイン必須 | 対象サイトへログインしてセッション保存 | 
| `Authentication required` | 認証情報不足 | 有効な Cookie を設定 | 
| `Authentication failed` | 認証失敗 | 再ログインし Cookie を再インポート | 
| `Sign in to confirm you're not a bot` | YouTube Bot 認証 | 認証完了のうえセッションと回線を確認 | 
| `Sign in to confirm your age` | 年齢制限コンテンツ | 条件を満たすアカウントでログイン | 
| `Invalid cookies` | Cookie 無効 | 有効な Cookie を再取得・インポート | 
| `Cookies are no longer valid` | セッション失効 | 再ログイン | 
| `does not look like a Netscape format cookies file` | Cookie 形式不正 | 標準 Netscape 形式ファイルをインポート | 
| `CookieLoadError` / `http.cookiejar.LoadError` | Cookie ファイル解析失敗 | 文字コードと Netscape 形式を確認し再出力 | 
| `Session expired` | セッション期限切れ | 再ログイン | 

</details>

<details>
<summary><strong>5. ダウンロード処理エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Unable to download video data` | メディアデータ取得失敗 | 後続の詳細エラーを確認 | 
| `Unable to download webpage` | ページ取得失敗 | 回線・ログイン状態・HTTP ステータス確認 | 
| `Unable to download API page` | API リクエスト失敗 | 回線と解析コンポーネントを確認 | 
| `ContentTooShortError` | データ欠損 | 回線変更後に再ダウンロード | 
| `fragment not found` | セグメント不存在 | 再解析して最新 URL を取得 | 
| `giving up after retries` | リトライ上限超過 | 根本原因を確認し無限再試行を避ける | 
| `The downloaded file is empty` | 0 バイト取得 | URL・権限・形式を確認 | 
| `Unable to resume` | レジューム不可 | 一時ファイル確認または新規タスク作成 | 
| `Unable to rename file` | ファイル名変更失敗 | ファイルロック・パス・権限を確認 | 
| `HTTP Error 403 during download` | メディアサーバー拒否 | 再解析しログインと回線を確認 | 

</details>

<details>
<summary><strong>6. FFmpeg・メディア処理エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `FFmpeg not found` | FFmpeg 欠損 | FFmpeg 修復・更新、ウイルス対策隔離を確認 | 
| `ffmpeg exited with code 1` | メディア処理失敗 | 完全な FFmpeg ログを確認 | 
| `Invalid data found when processing input` | 入力ファイル破損・異常 | 再ダウンロードして入力を確認 | 
| `moov atom not found` | MP4 不完全・破損 | 再ダウンロードまたは結合工程を確認 | 
| `Unknown encoder` | エンコーダ非対応 | FFmpeg ビルド対応を確認 | 
| `Encoder not found` | 指定エンコーダなし | コーデック変更または FFmpeg 修復 | 
| `Decoder not found` | デコーダ不足 | FFmpeg を更新 | 
| `Error initializing output stream` | 出力パラメータ非互換 | 変換設定を既定に戻す | 
| `Could not write header` | ヘッダー書き込み失敗 | 出力形式・コーデック・フォルダ権限を確認 | 
| `Error opening output file` | 出力ファイル作成不可 | パスと書き込み権限を確認 | 
| `Unable to merge formats` | 映像・音声結合失敗 | FFmpeg・一時ファイル・空き容量を確認 | 
| `Conversion failed` | 形式変換失敗 | 直前の詳細エラーログを確認 | 
| `Cannot allocate memory` | メモリ確保失敗 | 同時実行数と変換負荷を下げる | 

</details>

<details>
<summary><strong>7. ファイルシステム・ストレージエラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Permission denied` | アクセス権限不足 | 権限付与または保存先変更 | 
| `Access is denied` | システムによるアクセス拒否 | 権限とファイル使用中状態を確認 | 
| `No space left on device` | 容量不足 | 空き容量確保または保存先変更 | 
| `Disk quota exceeded` | 容量クォータ超過 | ストレージ・アカウント上限を確認 | 
| `Read-only file system` | 読み取り専用ストレージ | 書き込み可能なフォルダへ変更 | 
| `FileNotFoundError` | ファイル／フォルダ不存在 | 保存パスと一時ファイルを確認 | 
| `File name too long` | ファイル名・パス長超過 | ファイル名またはパスを短縮 | 
| `Invalid argument` | 不正なパス・引数 | 禁止文字やカスタム引数を確認 | 
| `WinError 32` | 他プロセスが使用中 | プレーヤーやプレビューを閉じる | 
| `WinError 5` | Windows アクセス拒否 | 権限・セキュリティソフトを確認 | 
| `File already exists` | 同名ファイル存在 | リネームまたは重複ポリシーを調整 | 
| `Input/output error` | ストレージ I/O 異常 | ディスク状態とファイルシステムを確認 | 

</details>

<details>
<summary><strong>8. Bilibili 固有エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `412 Precondition Failed` | アクセス制限発動 | リクエスト頻度削減・ログインと回線確認 | 
| `-101` | 未ログイン | 有効なログインセッションを再設定 | 
| `-111` | CSRF 検証失敗 | 完全なセッションで再ログイン | 
| `-400` | パラメータ異常 | 解析コンポーネントを更新 | 
| `-403` / `-10403` | 権限不足・地域/著作権制限 | アカウント権限と地域制限を確認 | 
| `-404` | リソース不存在 | 作品状態を確認 | 
| `-412` | リクエスト制限 | リクエスト停止のうえ回線確認 | 
| `-509` | 頻度超過 | 同時数とリクエスト頻度を削減 | 
| `-352` | セキュリティ検証 | 公式ページで必要な認証を完了 | 
| `Failed to connect to api.bilibili.com` | Bilibili API 接続不可 | DNS・回線・プロキシを確認 | 

</details>

<details>
<summary><strong>9. YouTube 固有エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Sign in to confirm you're not a bot` | Bot 認証要求 | ログイン状態と回線を確認 | 
| `No supported JavaScript runtime could be found` | JS ランタイム不足 | Windows は `Deno`、Android は `QuickJS` を確認 | 
| `Signature extraction failed` | 署名解析失敗 | `yt-dlp` と関連コンポーネントを更新 | 
| `nsig extraction failed` | JS チャレンジ処理異常 | `yt-dlp`・JS ランタイム・`yt-dlp-ejs` を更新 | 
| `n challenge solving failed` | JS チャレンジ解決失敗 | `Deno` / `QuickJS` と `yt-dlp-ejs` を確認 | 
| `PO Token` | 追加認証トークン要求 | コンポーネント更新・上流ドキュメント参照 | 
| `SABR` | 配信方式変更 | `yt-dlp` 更新・別形式を試行 | 
| `Only images are available for download` | 動画・音声ストリーム未取得 | JS ランタイムと解析器を確認 | 
| `The following content is not available on this app` | クライアント制限 | コンポーネント更新・視聴条件を確認 | 

</details>

<details>
<summary><strong>10. Instagram / X / Facebook 固有エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `No video formats found` | メディア形式未取得 | Cookie 確認・解析器更新 | 
| `Login required` | ログイン必須 | 有効なセッションを設定 | 
| `Rate-limit reached` | レート制限到達 | タスク停止・同時数削減 | 
| `This tweet is unavailable` | 投稿アクセス不可 | 元 URL と公開範囲を確認 | 
| `Unable to extract media` | メディア情報抽出失敗 | コンポーネント更新・投稿種別確認 | 
| `Please wait a few minutes before you try again` | 一時的なアクセス制限 | 連続再試行を止め解除を待つ | 

</details>

<details>
<summary><strong>11. Windows クライアント動作エラー</strong></summary>

| エラーキーワード | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `Windows App Runtime` | 同梱ランタイムの欠損・破損 | 公式アーカイブを再展開（`.exe` のみ移動しない） | 
| `0xc000007b` | 依存ライブラリ・アーキテクチャ不一致 | アーカイブ再展開・Visual C++ ランタイム確認 | 
| `0xc0000135` | 必須ランタイム不足 | アーカイブ再展開・.NET 依存関係確認 | 
| `DLL not found` | DLL 欠損 | 配布ファイル整合性とウイルス対策隔離を確認 | 
| `WebView2 Runtime not found` | ブラウザランタイム不足 | Microsoft Edge WebView2 Runtime を導入 | 
| `ModuleNotFoundError` | Python モジュール欠損 | コアエンジン確認・アーカイブ再展開 | 
| `Address already in use` | ローカルポート競合 | ポート（既定 `58000`）と残留プロセスを確認 | 
| `WinError 10048` | ローカルポート使用中 | 稼働中サービスプロセスを確認 | 
| `WinError 10061` | ローカル接続拒否 | コアエンジンが起動しているか確認 | 
| `Failed to start server` | コアサービス起動失敗 | サービスログと依存コンポーネントを確認 | 

</details>

<details>
<summary><strong>12. Android クライアント動作エラー</strong></summary>

| エラーキーワード・現象 | 主な原因 | 対処法 | 
| ----- | ----- | ----- | 
| `INSTALL_FAILED_UPDATE_INCOMPATIBLE` | 署名競合 | データバックアップ後に旧版をアンインストール | 
| `INSTALL_FAILED_INSUFFICIENT_STORAGE` | ストレージ不足 | 空き容量を確保 | 
| `INSTALL_FAILED_OLDER_SDK` | Android バージョン不足 | Android 8.0 以上が必要 | 
| `SecurityException` | 権限・システム制限 | 権限と OS 互換性を確認 | 
| `EACCES` | ストレージアクセス拒否 | 権限再付与または保存先変更 | 
| `ENOSPC` | ストレージ満杯 | 空き容量を確保 | 
| `OutOfMemoryError` | メモリ不足 | 同時タスク削減・アプリ再起動 | 
| `ANR` | 応答なし | 再起動のうえ再現手順を報告 | 
| `SIGSEGV` | ネイティブ異常終了 | 最新版へ更新しクラッシュログを報告 | 
| 起動時白画面 | 初期化・保存状態異常 | 強制停止・キャッシュ削除・更新 | 
| バックグラウンド停止 | OS バックグラウンド制限 | バッテリー最適化除外とバックグラウンド許可 | 

</details>

## 不具合報告

上記で解決しない場合は [GitHub Issues](https://github.com/baishu136/OmniDownloader/issues) までご報告ください。

* **最低限ご提供いただきたい情報**：OmniDownloader バージョン、クライアント種別（Android / Windows / iOS / Web）、対象プラットフォームと公開サンプル URL、完全なエラーログ。

* **あると助かる情報**：OS バージョン、端末型番／スペック、`yt-dlp` 等のコンポーネントバージョン、Cookie／プロキシの有無、再現手順、スクリーンショットや画面録画。

> **プライバシー注意**：ログやスクリーンショットを公開する前に必ずマスキングし、**Cookie・トークン・パスワード等の機密情報は絶対に公開しないでください**。

## ビルド / クイックスタート

各プラットフォームの詳細なビルド手順・依存関係はそれぞれのドキュメントを参照してください：

* **Windows（Python 3.12 + .NET 8 / Windows App SDK 1.6）**：[windows/README.md](windows/README.md) ・ [windows/winui3/README.md](windows/winui3/README.md)

  ```
  # ローカルコアサービスのデバッグ起動
  python -m uvicorn omni_server:app --app-dir windows --host 127.0.0.1 --port 58000
  
  # WinUI 3 クライアントのビルドと起動
  powershell -ExecutionPolicy Bypass -File "windows\winui3\build_winui.ps1" -RunApp
  
  ```

* **Android（Gradle / Android Studio）**：リポジトリルートで `./gradlew assembleDebug` を実行。

* **iOS（Xcode 16.4+）**：`OmniDownloader-iOS/OmniDownloader.xcodeproj` を開いてビルド。署名・CI の詳細は [OmniDownloader-iOS/README_IOS.md](OmniDownloader-iOS/README_IOS.md) を参照。

* **ローカル CLI ツール**：Windows ローカル REST API 経由でキューを制御可能。詳細は [agent-harness/OMNIDOWNLOADER.md](agent-harness/OMNIDOWNLOADER.md) を参照。

## ライセンスと免責事項

本プロジェクトは [MIT License](LICENSE) の下で公開されています。

OmniDownloader の一部機能はサードパーティのプラットフォーム API およびオープンソースコンポーネントに依存しており、仕様変更・アクセス制限・ネットワーク環境により正常に動作しない場合があります。正当な利用権限のあるコンテンツのみを対象とし、関連法令および各プラットフォームの利用規約を遵守してください。

## ☕ スポンサー・支援

本プロジェクトがお役に立ちましたら、作者へのご支援をご検討ください。継続的なメンテナンスと改善の大きな励みになります。

* **Afdian（爱发电）**：[https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)

* **支援用 QR コード**：

<p align="center">
<img src="docs/images/sponsor_reward.png" width="240" alt="支援用 QR コード" />
</p>

## Star History

[Star History Chart](https://www.star-history.com/#baishu136/OmniDownloader&Date)
