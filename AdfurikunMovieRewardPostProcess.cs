#if UNITY_4_0 || UNITY_4_0_1 || UNITY_4_1 || UNITY_4_2 || UNITY_4_3 || UNITY_4_5 || UNITY_4_6 || UNITY_4_7 || UNITY_4_8 || UNITY_4_9
#elif UNITY_IPHONE || UNITY_IOS

using UnityEngine;
using UnityEditor;
using UnityEditor.Callbacks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor.iOS.Xcode;

/// <summary>
/// Adfurikun 各アダプターSDKが提供する、SPM(Swift Package Manager)経由の
/// xcframeworkをXcodeプロジェクトにEmbedするPostProcessBuildスクリプトです。
///
/// SPM経由で導入されるxcframeworkは動的フレームワークのため、アプリのFrameworksフォルダに
/// 埋め込まれていないと起動時にクラッシュします。しかし、Unityの書き出し（PostProcessBuild）
/// 実行時点ではXcode側のパッケージ解決がまだ行われておらず、xcframeworkの実体が
/// 存在しないケースがあります。
///
/// そのため、pbxprojに静的な埋め込み設定を書き込む方式ではなく、
/// 実際のXcodeビルド実行時（パッケージ解決が完了した後）にシェルスクリプトで
/// xcframeworkから該当プラットフォームのフレームワークを取り出し、コピー・署名する
/// Run Scriptビルドフェーズを追加する方式を採用しています。
///
/// あわせて、静的ライブラリ内のカテゴリ（Objective-Cのcategory）が正しくリンクされるよう、
/// Other Linker Flagsに "-ObjC" を追加します。
///
/// Pangle(PAGAdSDK)を利用する場合は、リソースバンドル(PAGAdSDK.bundle)が
/// 自動ではUnityFramework.framework内に配置されないため、
/// UnityFrameworkターゲットにRun Scriptビルドフェーズを追加してコピーします。
/// AdMob(AdfurikunAdMob)のリソースバンドル(AdfurikunAdMob_AdfurikunAdMob.bundle)も同様です。
/// </summary>
public class AdfurikunMovieRewardPostProcess {

    // ============================================================
    // ▼ 開発者設定項目 ▼
    // 利用するアドネットワークSDKに応じて true / false を設定してください。
    // ============================================================
    private static bool useAppLovin = true;
    private static bool useMaio = true;
    private static bool useAfio = true;
    private static bool useInMobi = true;
    private static bool useVungle = true;
    private static bool usePangle = true;
    private static bool useAdMob = true;

    // AdMobを利用する場合は、useAdMob を true にした上で、下記の admobApplicationIdentifier をAdMob管理画面で発行された自身のアプリIDに書き換えてください。
    // （初期値はGoogleが公開しているテスト用アプリIDです。このままリリースビルドに使用すると本番の広告が配信されませんのでご注意ください）
    private static string admobApplicationIdentifier = "ca-app-pub-3940256099942544~1458002511";
    // ============================================================
    // ▲ 開発者設定項目はここまで ▲
    // ============================================================

    // Run Scriptビルドフェーズの名前（追加・削除の両方で使用するため定数化）
    private const string EmbedFrameworksPhaseName = "Embed Adfurikun SPM Frameworks";
    private const string CopyPAGAdSDKBundlePhaseName = "Copy PAGAdSDK Bundle";
    private const string CopyAdMobBundlePhaseName = "Copy AdfurikunAdMob Bundle";

    private struct SpmFrameworkEntry {
        public string TargetFolderName; // SourcePackages/<package>/<ここ>/
        public string XcframeworkName;  // <ここ>.xcframework (拡張子なし)
        public SpmFrameworkEntry(string targetFolderName, string xcframeworkName) {
            TargetFolderName = targetFolderName;
            XcframeworkName = xcframeworkName;
        }
    }

    // 各 *SpmPackageDirName は SourcePackages からの相対パスです。
    // url指定の binaryTarget は "artifacts/<package>"、
    // リポジトリ同梱(path指定)の binaryTarget は "checkouts/<リポジトリ名>" に展開されます。
    private static string appLovinSpmPackageDirName = "artifacts/applovin-max-swift-package";
    private static SpmFrameworkEntry[] appLovinFrameworks = {
        new SpmFrameworkEntry("AppLovinSDK", "AppLovinSDK"),
    };

    private static string maioSpmPackageDirName = "artifacts/adfurikun-spm-maio";
    private static SpmFrameworkEntry[] maioFrameworks = {
        new SpmFrameworkEntry("Maio", "Maio"),
    };

    // Afio(Adfurikun-SPM-Afio)は依存先の amoad-ios-sdk に OMSDK_Cyberagentcojp3.xcframework が
    // path指定で同梱されているため、checkouts 配下を参照する。
    // （同梱の AMoAd.xcframework は静的ライブラリのためEmbed不要）
    private static string afioSpmPackageDirName = "checkouts/amoad-ios-sdk";
    private static SpmFrameworkEntry[] afioFrameworks = {
        new SpmFrameworkEntry("Modules", "OMSDK_Cyberagentcojp3"),
    };

    private static string inMobiSpmPackageDirName = "artifacts/inmobisdk-swift-package";
    private static SpmFrameworkEntry[] inMobiFrameworks = {
        new SpmFrameworkEntry("InMobiSDK", "InMobiSDK"),
    };

    private static string vungleSpmPackageDirName = "artifacts/vungleadssdk-swiftpackagemanager";
    private static SpmFrameworkEntry[] vungleFrameworks = {
        new SpmFrameworkEntry("VungleAdsSDK", "VungleAdsSDK"),
    };


    // Unityがビルド完了後のXcodeプロジェクトに対して自動的に呼び出すコールバックです。
    [PostProcessBuild]
    public static void OnPostprocessBuild(BuildTarget buildTarget, string path) {

        if (buildTarget == BuildTarget.iOS) {
            string projectPath = PBXProject.GetPBXProjectPath(path);

            // ===== PBXProjectへの読み込み前に、既存の同名Run Scriptフェーズを除去 =====
            // PBXProjectのpublic APIには「名前を指定してビルドフェーズを削除する」手段がないため、
            // 読み込み前の生テキストの段階で、対象フェーズのブロックとターゲットからの参照を
            // 削除しておく。これにより、この後 AddShellScriptBuildPhase で無条件に追加しても
            // 重複が発生せず、かつスクリプト内容を変更した場合も常に最新の内容に置き換わる。
            string rawProjectText = File.ReadAllText(projectPath);
            rawProjectText = RemoveShellScriptBuildPhaseByName(rawProjectText, EmbedFrameworksPhaseName);
            rawProjectText = RemoveShellScriptBuildPhaseByName(rawProjectText, CopyPAGAdSDKBundlePhaseName);
            rawProjectText = RemoveShellScriptBuildPhaseByName(rawProjectText, CopyAdMobBundlePhaseName);
            File.WriteAllText(projectPath, rawProjectText);

            PBXProject project = new PBXProject();
            project.ReadFromFile(projectPath);
            string mainTargetGuid = project.GetUnityMainTargetGuid();

            var entries = new List<(SpmFrameworkEntry entry, string spmPackageDirName)>();
            if (useAppLovin) foreach (var e in appLovinFrameworks) entries.Add((e, appLovinSpmPackageDirName));
            if (useMaio)     foreach (var e in maioFrameworks)     entries.Add((e, maioSpmPackageDirName));
            if (useAfio)     foreach (var e in afioFrameworks)     entries.Add((e, afioSpmPackageDirName));
            if (useInMobi)   foreach (var e in inMobiFrameworks)   entries.Add((e, inMobiSpmPackageDirName));
            if (useVungle)   foreach (var e in vungleFrameworks)   entries.Add((e, vungleSpmPackageDirName));

            // 対象SDKのxcframeworkをEmbedするRun Scriptビルドフェーズを追加する
            // （直前に同名の既存フェーズを除去済みのため、常に最新内容で追加される）
            if (entries.Count > 0) {
                string shellScript = BuildEmbedShellScript(entries);
                project.AddShellScriptBuildPhase(
                    mainTargetGuid,
                    EmbedFrameworksPhaseName,
                    "/bin/sh",
                    shellScript
                );
            }

            // 各SDKに含まれる静的ライブラリ内のObjective-Cカテゴリが正しくリンクされるよう、
            // Other Linker Flags (OTHER_LDFLAGS) に "-ObjC" を追加する。
            // これを設定しないと、カテゴリで拡張されたメソッドが実行時に
            // "unrecognized selector" 等のクラッシュを起こすことがある。
            // （UpdateBuildPropertyを使っているため、この設定自体はもともと冪等です）
            AddObjCLinkerFlag(project, mainTargetGuid);

            // Unity 2022以降など、ネイティブコードのリンクが UnityFramework ターゲット側で
            // 行われる構成のプロジェクトにも対応するため、存在する場合は同ターゲットにも設定する。
            string unityFrameworkTargetGuid = TryGetUnityFrameworkTargetGuid(project);
            if (!string.IsNullOrEmpty(unityFrameworkTargetGuid) && unityFrameworkTargetGuid != mainTargetGuid) {
                AddObjCLinkerFlag(project, unityFrameworkTargetGuid);
            }

            // Pangle(PAGAdSDK)利用時、リソースバンドル(PAGAdSDK.bundle)を
            // UnityFramework.framework内にコピーするRun Scriptビルドフェーズを追加する。
            // （直前に同名の既存フェーズを除去済みのため、常に最新内容で追加される）
            if (usePangle) {
                string pangleTargetGuid = string.IsNullOrEmpty(unityFrameworkTargetGuid) ? mainTargetGuid : unityFrameworkTargetGuid;
                AddCopyPAGAdSDKBundlePhase(project, pangleTargetGuid);
            }

            if (useAdMob) {
                // AdMob(AdfurikunAdMob)利用時、ネイティブ広告用xibを含むリソースバンドル
                // (AdfurikunAdMob_AdfurikunAdMob.bundle)をUnityFramework.framework内に
                // コピーするRun Scriptビルドフェーズを追加する。
                // （直前に同名の既存フェーズを除去済みのため、常に最新内容で追加される）
                string admobTargetGuid = string.IsNullOrEmpty(unityFrameworkTargetGuid) ? mainTargetGuid : unityFrameworkTargetGuid;
                AddCopyAdMobBundlePhase(project, admobTargetGuid);

                string plistPath = Path.Combine(path, "Info.plist");
                var plist = new PlistDocument();
                plist.ReadFromFile(plistPath);
                // GoogleMobileAds 側の PostProcess(PListProcessor) など、既存設定がある場合は上書きしない
                if (!plist.root.values.ContainsKey("GADApplicationIdentifier")) {
                    plist.root.SetString("GADApplicationIdentifier", admobApplicationIdentifier);
                    plist.WriteToFile(plistPath);
                }
            }

            project.WriteToFile(projectPath);
        }
    }

    /// <summary>
    /// 指定したターゲットの Other Linker Flags (OTHER_LDFLAGS) に "-ObjC" を追加する。
    /// </summary>
    private static void AddObjCLinkerFlag(PBXProject project, string targetGuid) {
        // 既存の "-ObjC" を一度取り除いてから追加することで、
        // 複数回ビルドしても重複登録されないようにする（冪等化）
        string[] objcFlag = { "-ObjC" };
        project.UpdateBuildProperty(targetGuid, "OTHER_LDFLAGS", objcFlag, objcFlag);
    }

    /// <summary>
    /// UnityFrameworkターゲットのGUIDを取得する。
    /// 古いUnityバージョンなど、UnityFrameworkターゲットが存在しない/API非対応の場合はnullを返す。
    /// </summary>
    private static string TryGetUnityFrameworkTargetGuid(PBXProject project) {
        try {
            return project.GetUnityFrameworkTargetGuid();
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>
    /// pbxproj本文（PBXProjectへの読み込み前の生テキスト）から、指定した名前を持つ
    /// Run Scriptビルドフェーズ（PBXShellScriptBuildPhase）を、その定義ブロックと
    /// ターゲットのbuildPhases配列内の参照の両方から除去する。
    ///
    /// 対象フェーズが存在しない場合は何もせず、渡されたテキストをそのまま返す。
    ///
    /// 前提: Unityの PBXProject.WriteToFile が出力する標準的な整形（各キーが1行、
    /// 配列は "(" ")" 、辞書は "{" "}" で1行ずつ）に依存している。
    /// shellScript の値は1行にエスケープされた文字列として出力されるため、
    /// ブロックの終端は「そのフェーズの辞書を閉じる単独の "};" 行」として検出できる。
    /// </summary>
    private static string RemoveShellScriptBuildPhaseByName(string pbxprojText, string phaseName) {
        string escapedName = Regex.Escape(phaseName);

        // 1. フェーズの定義ブロックをすべて除去する（同名の重複が複数あっても全件対象）。
        //    開始位置（GUIDの行）の直後に isa = PBXShellScriptBuildPhase; が続くことを
        //    条件に含めることで、対象を確実にRun Scriptビルドフェーズに限定する。
        //    そこから、辞書を閉じる単独の "};" 行までを削除する。
        //    ブロック内の配列（inputPaths 等）は ");" で閉じるため、
        //    最初に出現する単独の "};" 行が、このフェーズ自体の閉じ括弧になる。
        //    マッチしなければ何も置換されず、pbxprojText はそのまま返る。
        string blockPattern =
            @"[0-9A-Fa-f]{24}\s*/\*\s*" + escapedName + @"\s*\*/\s*=\s*\{\s*\n\s*isa\s*=\s*PBXShellScriptBuildPhase;[\s\S]*?\n[ \t]*\};\r?\n";
        pbxprojText = Regex.Replace(pbxprojText, blockPattern, "");

        // 2. ターゲットの buildPhases 配列内にある、このフェーズへの参照行をすべて除去する。
        //    GUIDの値を指定せず、コメント部分のフェーズ名でマッチさせることで、
        //    重複していたGUIDがいくつあっても取りこぼさず削除できるようにしている。
        //    （参照行自体はisaを持たないため、ブロック削除側の限定に加えて、
        //    上記1で対象ブロックそのものをisa限定済みであることが安全性の担保になる）
        //    例: "\t\t\t\t1A2B3C4D5E6F7A8B9C0D1E2F /* Embed Adfurikun SPM Frameworks */,\n"
        string referencePattern =
            @"[ \t]*[0-9A-Fa-f]{24}\s*/\*\s*" + escapedName + @"\s*\*/,\r?\n";
        pbxprojText = Regex.Replace(pbxprojText, referencePattern, "");

        return pbxprojText;
    }

    /// <summary>
    /// PAGAdSDK.bundle（Pangle SDKのリソースバンドル）を、ビルド生成物中の
    /// AdsGlobalPackage_AdsGlobalPackage.bundle 配下から取り出し、
    /// UnityFramework.framework 直下にコピーするRun Scriptビルドフェーズを、
    /// UnityFrameworkターゲットに追加します。
    /// 開発者がこのメソッドを編集する必要は通常ありません。
    /// </summary>
    private static void AddCopyPAGAdSDKBundlePhase(PBXProject project, string unityFrameworkTargetGuid) {
        if (string.IsNullOrEmpty(unityFrameworkTargetGuid)) {
            Debug.LogError("[AdfurikunPostProcess] UnityFrameworkターゲットが取得できなかったため、PAGAdSDK.bundleのコピー設定をスキップしました。usePangle を利用する場合は、対応しているUnityバージョンかご確認ください。");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("set -e");
        sb.AppendLine();
        sb.AppendLine("BUNDLE_SRC=\"${BUILT_PRODUCTS_DIR}/AdsGlobalPackage_AdsGlobalPackage.bundle/PAGAdSDK.bundle\"");
        sb.AppendLine("BUNDLE_DEST=\"${TARGET_BUILD_DIR}/${UNLOCALIZED_RESOURCES_FOLDER_PATH}/PAGAdSDK.bundle\"");
        sb.AppendLine();
        sb.AppendLine("if [ ! -d \"${BUNDLE_SRC}\" ]; then");
        sb.AppendLine("  echo \"error: PAGAdSDK.bundle not found at ${BUNDLE_SRC}\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("mkdir -p \"$(dirname \"${BUNDLE_DEST}\")\"");
        sb.AppendLine("rm -rf \"${BUNDLE_DEST}\"");
        sb.AppendLine("ditto \"${BUNDLE_SRC}\" \"${BUNDLE_DEST}\"");

        project.AddShellScriptBuildPhase(
            unityFrameworkTargetGuid,
            CopyPAGAdSDKBundlePhaseName,
            "/bin/sh",
            sb.ToString()
        );
    }

    /// <summary>
    /// AdfurikunAdMob_AdfurikunAdMob.bundle（AdfurikunAdMobのリソースバンドル）を、
    /// UnityFramework.framework 直下にコピーするRun Scriptビルドフェーズを、
    /// UnityFrameworkターゲットに追加します。
    ///
    /// AdfurikunAdMob はネイティブ広告のレイアウト(MovieNativeAdView6019.xib)を
    /// SWIFTPM_MODULE_BUNDLE 経由で読み込みますが、SPMパッケージがUnityFrameworkに
    /// 静的リンクされる構成ではバンドルが自動で配置されません。
    /// バンドルが見つからない場合、ネイティブ広告の受信時に
    /// "unable to find bundle named AdfurikunAdMob_AdfurikunAdMob" でクラッシュします。
    /// 開発者がこのメソッドを編集する必要は通常ありません。
    /// </summary>
    private static void AddCopyAdMobBundlePhase(PBXProject project, string unityFrameworkTargetGuid) {
        if (string.IsNullOrEmpty(unityFrameworkTargetGuid)) {
            Debug.LogError("[AdfurikunPostProcess] UnityFrameworkターゲットが取得できなかったため、AdfurikunAdMob_AdfurikunAdMob.bundleのコピー設定をスキップしました。useAdMob を利用する場合は、対応しているUnityバージョンかご確認ください。");
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("set -e");
        sb.AppendLine();
        sb.AppendLine("BUNDLE_SRC=\"${BUILT_PRODUCTS_DIR}/AdfurikunAdMob_AdfurikunAdMob.bundle\"");
        sb.AppendLine("BUNDLE_DEST=\"${TARGET_BUILD_DIR}/${UNLOCALIZED_RESOURCES_FOLDER_PATH}/AdfurikunAdMob_AdfurikunAdMob.bundle\"");
        sb.AppendLine();
        sb.AppendLine("if [ ! -d \"${BUNDLE_SRC}\" ]; then");
        sb.AppendLine("  echo \"error: AdfurikunAdMob_AdfurikunAdMob.bundle not found at ${BUNDLE_SRC}\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("mkdir -p \"$(dirname \"${BUNDLE_DEST}\")\"");
        sb.AppendLine("rm -rf \"${BUNDLE_DEST}\"");
        sb.AppendLine("ditto \"${BUNDLE_SRC}\" \"${BUNDLE_DEST}\"");

        project.AddShellScriptBuildPhase(
            unityFrameworkTargetGuid,
            CopyAdMobBundlePhaseName,
            "/bin/sh",
            sb.ToString()
        );
    }

    /// <summary>
    /// ビルド実行時（Xcodeのパッケージ解決完了後）に、対象SDKのxcframeworkから
    /// ビルド対象プラットフォーム（実機／シミュレータ）に合致するスライスを取り出し、
    /// アプリのFrameworksフォルダへコピー・署名するシェルスクリプトを生成します。
    /// 開発者がこのメソッドを編集する必要は通常ありません。
    /// </summary>
    private static string BuildEmbedShellScript(List<(SpmFrameworkEntry entry, string spmPackageDirName)> entries) {
        var sb = new StringBuilder();
        sb.AppendLine("set -e");
        sb.AppendLine();
        // Unityが書き出すXcodeプロジェクトの構成上、SPMのパッケージは
        // DerivedData配下の "<ProjectRoot>/SourcePackages" に展開される。
        // ただし BUILD_DIR はビルドの種類によって階層の深さが異なるため、固定の相対パスでは求められない。
        //   通常ビルド: <DerivedData>/<Proj>/Build/Products
        //   Archive   : <DerivedData>/<Proj>/Build/Intermediates.noindex/ArchiveIntermediates/<Scheme>/BuildProductsPath
        // そのため BUILD_DIR から親ディレクトリを順にたどり、DerivedData のプロジェクトフォルダ
        // （Build と SourcePackages/checkouts が同じ階層に並んでいる場所）を探して、その SourcePackages を採用する。
        // xcodebuild の -clonedSourcePackagesDirPath 等で展開先を変更している場合は、
        // ビルド設定 ADFURIKUN_SPM_ROOT にその SourcePackages ディレクトリを絶対パスで指定すればそちらを優先する。
        sb.AppendLine("if [ -n \"${ADFURIKUN_SPM_ROOT}\" ]; then");
        sb.AppendLine("  SPM_ROOT=\"${ADFURIKUN_SPM_ROOT}\"");
        sb.AppendLine("else");
        sb.AppendLine("  SPM_ROOT=\"\"");
        sb.AppendLine("  SEARCH_DIR=\"${BUILD_DIR}\"");
        sb.AppendLine("  while [ -n \"${SEARCH_DIR}\" ] && [ \"${SEARCH_DIR}\" != \"/\" ]; do");
        sb.AppendLine("    if [ -d \"${SEARCH_DIR}/Build\" ] && [ -d \"${SEARCH_DIR}/SourcePackages/checkouts\" ]; then");
        sb.AppendLine("      SPM_ROOT=\"${SEARCH_DIR}/SourcePackages\"");
        sb.AppendLine("      break");
        sb.AppendLine("    fi");
        // dirname の結果が変わらなくなったら（"/" や "." に到達したら）探索を終了する。
        // 相対パスが渡された場合でも無限ループにならないようにするため。
        sb.AppendLine("    PARENT_DIR=$(dirname \"${SEARCH_DIR}\")");
        sb.AppendLine("    if [ \"${PARENT_DIR}\" = \"${SEARCH_DIR}\" ]; then");
        sb.AppendLine("      break");
        sb.AppendLine("    fi");
        sb.AppendLine("    SEARCH_DIR=\"${PARENT_DIR}\"");
        sb.AppendLine("  done");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("if [ -z \"${SPM_ROOT}\" ] || [ ! -d \"${SPM_ROOT}/checkouts\" ]; then");
        sb.AppendLine("  echo \"error: SourcePackages not found (BUILD_DIR=${BUILD_DIR}). Package resolution may not have completed. If you use -clonedSourcePackagesDirPath, set ADFURIKUN_SPM_ROOT to the absolute path of that directory.\"");
        sb.AppendLine("  exit 1");
        sb.AppendLine("fi");
        sb.AppendLine();
        sb.AppendLine("DEST=\"${TARGET_BUILD_DIR}/${FRAMEWORKS_FOLDER_PATH}\"");
        sb.AppendLine("mkdir -p \"${DEST}\"");
        sb.AppendLine();

        foreach (var (entry, spmPackageDirName) in entries) {
            string xcframeworkDir = $"\"${{SPM_ROOT}}/{spmPackageDirName}/{entry.TargetFolderName}/{entry.XcframeworkName}.xcframework\"";
            string frameworkName = entry.XcframeworkName;

            sb.AppendLine($"# ===== {frameworkName} =====");
            sb.AppendLine($"XCFW={xcframeworkDir}");
            sb.AppendLine("if [ ! -d \"${XCFW}\" ]; then");
            sb.AppendLine($"  echo \"error: {frameworkName}.xcframework not found at ${{XCFW}}\"");
            sb.AppendLine("  exit 1");
            sb.AppendLine("fi");
            sb.AppendLine();
            sb.AppendLine("if [ \"${PLATFORM_NAME}\" = \"iphonesimulator\" ]; then");
            sb.AppendLine("  SLICE_DIR=$(find \"${XCFW}\" -maxdepth 1 -type d -iname \"*simulator*\" | head -n 1)");
            sb.AppendLine("else");
            sb.AppendLine("  SLICE_DIR=$(find \"${XCFW}\" -maxdepth 1 -type d -iname \"ios-arm64*\" ! -iname \"*simulator*\" ! -iname \"*maccatalyst*\" | head -n 1)");
            sb.AppendLine("fi");
            sb.AppendLine();
            sb.AppendLine("if [ -z \"${SLICE_DIR}\" ]; then");
            sb.AppendLine($"  echo \"error: no matching slice found in {frameworkName}.xcframework for platform ${{PLATFORM_NAME}}\"");
            sb.AppendLine("  exit 1");
            sb.AppendLine("fi");
            sb.AppendLine();
            sb.AppendLine($"SRC_FRAMEWORK=\"${{SLICE_DIR}}/{frameworkName}.framework\"");
            sb.AppendLine($"DEST_FRAMEWORK=\"${{DEST}}/{frameworkName}.framework\"");
            sb.AppendLine("rm -rf \"${DEST_FRAMEWORK}\"");
            sb.AppendLine("ditto \"${SRC_FRAMEWORK}\" \"${DEST_FRAMEWORK}\"");
            sb.AppendLine();
            sb.AppendLine("if [ \"${CODE_SIGNING_ALLOWED}\" = \"YES\" ]; then");
            sb.AppendLine("  /usr/bin/codesign --force --sign \"${EXPANDED_CODE_SIGN_IDENTITY}\" --preserve-metadata=identifier,entitlements,flags --timestamp=none \"${DEST_FRAMEWORK}\"");
            sb.AppendLine("fi");
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
#endif
