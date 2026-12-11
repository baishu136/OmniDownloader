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
  <img src="docs/images/screenshot.jpg" alt="OmniDownloader メイン画面" />
</p>

<p align="center">
  <img src="docs/images/screenshot-rules.jpg" alt="OmniDownloader Windows ダウンロードルール画面" />
</p>

**個人のオフラインアーカイブと素材整理のための、クロスプラットフォームなローカルメディアダウンローダー。**  
**Windows ネイティブデスクトップ（ローカル Web サービスを含む）**、**Android ネイティブ**、**iOS ネイティブ** に対応し、解析・マックス・トランスコードはすべて端末上で完結します。外部のクラウド解析サーバーには依存しません。

</div>

---

## ソフトウェアの位置づけ

OmniDownloader は単なるコマンドラインのラッパーではありません。**ローカル直結、実仕様の検証、各プラットフォームのネイティブ体験**を軸に据えた、個人向けのメディアアーカイブツールです：

- **ネイティブ抽出 + 汎用フォールバック**：主要な国内・海外の動画／画像プラットフォーム向けにネイティブ解析アダプターを実装。Windows と Android には `yt-dlp`（1,600 以上のサイト）を同梱し、動的読み込みページには内蔵ブラウザーによる取得で対応します。
- **厳格な内容検証**：対象作品の ID を照合し（推薦フィードで代替させない）、書き出し前にメディアプローブで実際の解像度・音声トラック・ファイル整合性を検証します。指定した画質やコーデックを無断で下げることはなく、書き出しに失敗した場合も検証済みキャッシュを保持して再ダウンロードなしで再試行できます。
- **データと認証情報のローカル化**：プラットフォームごとのブラウザーセッションと Cookie を分離し、OS レベルの暗号化（Windows DPAPI / iOS キーチェーン / Android ローカルストレージ）で保存します。API が平文の認証情報を返すことはありません。

---

## プラットフォームと対応範囲

| プラットフォーム | 動作環境 | コア技術 | 特長と入手方法 |
| :--- | :--- | :--- | :--- |
| **Windows デスクトップ統合版** | Windows 10 / 11 (x64) | .NET 8 WinUI 3 + Python FastAPI + 内蔵 FFmpeg / Deno | ポータブルで展開するだけ。ダウンロードルールエンジン、ミニウィンドウ、動画／画像ビューアー、WebView2 補助取得を内蔵し、ローカル Web UI も任意で有効化可能 · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) · [Windows ガイド](windows/README.md) |
| **Windows Web 単体版** | 同じ PC 上のブラウザー | 軽量 Win32 トレイプロセス + FastAPI Web サービス + 内蔵 FFmpeg | 既定で `127.0.0.1:58000` を待ち受け、デスクトップクライアントと設定・キュー・暗号化済み認証情報を共有。[CLI ツール](agent-harness/OMNIDOWNLOADER.md) からローカル API を呼び出し可能 · [Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) |
| **Android 版** | Android 8.0+ | Kotlin + Jetpack Compose + 内蔵 Python / yt-dlp / FFmpeg | ネイティブのフォアグラウンドダウンロードサービス、マルチスレッド分割ダウンロード、内蔵 WebView 取得と中継サーバー補助 · [最新 APK をダウンロード](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk) |
| **iOS 版** | iPhone / iPad (iOS 15.0+) | Swift 5.9 + SwiftUI + FFmpegKit (`libavformat`) | Bilibili、抖音、X、Pixiv、微博、WebKit 抽出、写真ライブラリへの書き出しにネイティブ対応。Python/yt-dlp ランタイムは含まず、自己署名でのインストールが必要 · [ビルドとサイドロードのガイド](OmniDownloader-iOS/README_IOS.md) |

---

## 主な機能

### 1. マルチプラットフォームの動画・音声・画像解析
- **国内プラットフォーム**：
  - **Bilibili**：単体動画、複数 P のエピソード、コレクションの認識に対応。4K / 1080P60 の DASH 分離ストリームと AVC/HEVC/AV1 コーデック選択、WBI 署名、独立したログイン状態をサポートします。
  - **抖音 / 快手 / 小紅書 / 微博 / 小黑盒**：短縮リンクと共有テキストの正規化、透かしなし動画と元画像の投稿抽出に対応。抖音は API 制限時にローカルブラウザーで高画質ソースを補完できます。
- **海外プラットフォーム**：
  - **YouTube / TikTok**：最大 4K ストリーム、Shorts、画像投稿の取得に対応。
  - **X (Twitter) / Instagram / Facebook / Pixiv / Reddit / Pinterest**：複数動画、高解像度画像の一括プレビューとアーカイブ。Pixiv Ugoira の元フレーム（`ZIP` / `MP4` / `GIF`）、X / Pixiv のクリエイターページからの一括画像取得にも対応します。
- **汎用サイトと補助取得**：Windows と Android には `yt-dlp` をフォールバックとして同梱。操作が複雑なページやログイン検証が必要なページは、内蔵ブラウザーのメディアスニッフィングや独自の中継サーバーで取得できます。

### 2. 書き出しモードとローカルトランスコード
- **動画の書き出し**：映像＋音声のマックス（`MP4` ストリームコピーで無劣化）、映像のみ（編集用に音声を除去）、HDR ストリームの表示。
- **音声の抽出**：そのまま抽出、または `MP3`、`M4A`、`FLAC`、`OPUS` へトランスコード。
- **アニメーション画像と画像投稿**：FFmpeg による `GIF` ↔ `MP4` の双方向パレット変換と形式検証。元画像の絞り込み、ライトボックスプレビュー、ZIP まとめ保存。高画質カバーの単独保存やメディアとの同時保存にも対応します。
- **ハードウェア高速化**：Windows では任意で GPU ハードウェアエンコードを利用できます。

### 3. 一括キューと自動ダウンロードルール
- **一括処理**：複数リンクや混在テキストからの自動抽出、TXT ファイルの読み込み、重複除去、コレクションのグループ化進捗カードに対応。
- **ダウンロードルールエンジン（Windows）**：プラットフォーム、ドメイン、URL パターン（部分一致 / ワイルドカード / 正規表現）、メディア種別、タイトル・作者のキーワード、長さの条件で照合し、「直接ダウンロード / 解析のみ / 確認 / 無視」を自動実行。さらに画質フォールバック、同名ファイルの処理（リネーム / スキップ / 上書き）、動画・画像（GIF を含む）・音声の保存先フォルダーをルールごとに制御できます。

### 4. セッション分離、ネットワークプロキシ、UI 体験
- **アカウントとプロキシ**：プラットフォームごとに分離された内蔵ブラウザーログインと Netscape `cookies.txt` の読み込みに対応。独自の HTTP / HTTPS / SOCKS5 プロキシと接続テストも利用できます。
- **デスクトップ体験と多言語対応**：Windows ではアクセントカラーのカスタマイズと複数の Fluent ウィンドウマテリアル（Default / Solid / Frosted Glass / Liquid Glass / Monochrome Halftone）を選択でき、同梱の Web UI にも反映されます。全プラットフォームで **日本語、English、简体中文、繁體中文** の 4 言語 UI を内蔵しています。

---

## ダウンロードとドキュメント

- **Android 最新ビルド**：[`OmniDownloader_LATEST.apk`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_LATEST.apk)
- **Windows デスクトップ統合版 / Web 単体版**：[GitHub Latest Release](https://github.com/baishu136/OmniDownloader/releases/latest) からポータブル版と `SHA256SUMS.txt` を取得してください
- **各プラットフォームのドキュメント**：[Windows ガイド](windows/README.md) · [WinUI 3 プロジェクト資料](windows/winui3/README.md) · [iOS ビルドとサイドロードのガイド](OmniDownloader-iOS/README_IOS.md) · [ローカル CLI リファレンス](agent-harness/OMNIDOWNLOADER.md)
- **完全なソースアーカイブ**：[`OmniDownloader_Source_LATEST.zip`](https://github.com/baishu136/OmniDownloader/releases/latest/download/OmniDownloader_Source_LATEST.zip)

---

## 制限事項

- 取得できる最高画質は、その時点のセッションで実際にアクセス可能なメディアストリームに依存し、プラットフォームの原本マスターと同一とは限りません。
- 本プロジェクトは、各プラットフォームの有料会員、投げ銭・課金特典、地域制限、DRM 保護を回避しません。
- リスク管理の CAPTCHA や対話的なログインが必要なページでは、内蔵ブラウザーまたは分離されたログインウィンドウでご自身で認証を完了する必要があります。

---

## ☕ スポンサーとサポート

本プロジェクトがお役に立ちましたら、ぜひスポンサーとして応援をお願いします。皆さまのご支援が継続的なメンテナンスと改善の原動力です。

- **Afdian（愛発電）**：[https://afdian.com/a/BaiShu123987](https://afdian.com/a/BaiShu123987)
- **投げ銭用 QR コード**（スキャンして応援）：

<p align="center">
  <img src="docs/images/sponsor_wechat.jpg" width="240" alt="WeChat Pay" />
  <img src="docs/images/sponsor_alipay.jpg" width="240" alt="Alipay" />
</p>

---

## 📄 ライセンスと免責事項

本プロジェクトは [MIT License](LICENSE) の下で公開されています。プログラミング学習および個人のオフラインアーカイブ用途を目的とします。解析・ダウンロードしたコンテンツの著作権は各プラットフォームおよび原作者に帰属します。各サービスの利用規約と現地の法令を遵守してください。
