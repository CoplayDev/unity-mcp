using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Localization
{
    /// <summary>Editor UI localization. English is the fallback language.</summary>
    internal static class McpLocalization
    {
        internal const string English = "en";
        internal const string SimplifiedChinese = "zh-CN";
        internal const string Japanese = "ja";
        internal const string Korean = "ko";
        internal const string Spanish = "es";
        internal const string French = "fr";

        private const string LanguagePrefKey = "MCPForUnity.Language";
        private static readonly Dictionary<string, string> LanguageNames = new Dictionary<string, string>
        {
            [English] = "English", [SimplifiedChinese] = "简体中文", [Japanese] = "日本語",
            [Korean] = "한국어", [Spanish] = "Español", [French] = "Français"
        };
        private static readonly Dictionary<string, Dictionary<string, string>> Translations =
            new Dictionary<string, Dictionary<string, string>>
            {
                [SimplifiedChinese] = new Dictionary<string, string>(), [Japanese] = new Dictionary<string, string>(),
                [Korean] = new Dictionary<string, string>(), [Spanish] = new Dictionary<string, string>(),
                [French] = new Dictionary<string, string>()
            };
        private static readonly Dictionary<VisualElement, string> Sources = new Dictionary<VisualElement, string>();
        private static readonly Dictionary<VisualElement, string> LastValues = new Dictionary<VisualElement, string>();

        static McpLocalization()
        {
            Add("Language", "语言", "言語", "언어", "Idioma", "Langue");
            Add("AI Asset Generation", "AI 资产生成", "AI アセット生成", "AI 에셋 생성", "Generación de assets con IA", "Génération d'assets par IA");
            Add("Enter your own provider API keys. Generation is triggered via MCP tools / CLI, not here. Keys are stored in your OS secure store (Keychain / Credential Manager / libsecret), never in the project.", "请输入你自己的服务商 API 密钥。生成操作通过 MCP 工具或 CLI 触发，而不是在此页面触发。密钥存储在操作系统安全存储中（Keychain / Credential Manager / libsecret），不会写入项目。", "プロバイダーの API キーを入力してください。生成はこの画面ではなく MCP ツールまたは CLI から実行します。キーは OS の安全なストア（Keychain / Credential Manager / libsecret）に保存され、プロジェクトには保存されません。", "사용자 API 키를 입력하세요. 생성은 이 화면이 아니라 MCP 도구 또는 CLI에서 실행됩니다. 키는 OS 보안 저장소(Keychain / Credential Manager / libsecret)에 저장되며 프로젝트에는 저장되지 않습니다.", "Introduce tus claves API. La generación se activa mediante herramientas MCP o CLI, no aquí. Las claves se guardan en el almacén seguro del sistema (Keychain / Credential Manager / libsecret), nunca en el proyecto.", "Saisissez vos clés API. La génération est déclenchée via les outils MCP ou la CLI, pas ici. Les clés sont stockées dans le coffre sécurisé du système (Keychain / Credential Manager / libsecret), jamais dans le projet.");
            Add("Refresh fal image, sound and 3D models, and OpenRouter images.", "刷新 fal 图像、声音和 3D 模型，以及 OpenRouter 图像。", "fal の画像・音声・3D モデルと OpenRouter の画像を更新します。", "fal 이미지, 사운드, 3D 모델 및 OpenRouter 이미지를 새로 고칩니다.", "Actualiza imágenes, sonidos y modelos 3D de fal, además de imágenes de OpenRouter.", "Actualise les images, sons et modèles 3D de fal, ainsi que les images OpenRouter.");
            Add("Checking model catalogs…", "正在检查模型目录…", "モデルカタログを確認中…", "모델 카탈로그 확인 중…", "Comprobando catálogos de modelos…", "Vérification des catalogues de modèles…");
            Add("Catalogs checked ", "目录检查完成 ", "カタログ確認済み ", "카탈로그 확인 완료 ", "Catálogos comprobados ", "Catalogues vérifiés ");
            Add(" · refreshed automatically every 24 hours", " · 每 24 小时自动刷新", " · 24 時間ごとに自動更新", " · 24시간마다 자동 새로 고침", " · se actualizan automáticamente cada 24 horas", " · actualisés automatiquement toutes les 24 heures");
            Add("3D Models", "3D 模型", "3D モデル", "3D 모델", "Modelos 3D", "Modèles 3D"); Add("2D Images", "2D 图像", "2D 画像", "2D 이미지", "Imágenes 2D", "Images 2D"); Add("Sound (fal.ai)", "声音（fal.ai）", "サウンド（fal.ai）", "사운드(fal.ai)", "Sonido (fal.ai)", "Son (fal.ai)");
            Add("Default container format for generated 3D models.", "生成的 3D 模型的默认容器格式。", "生成される 3D モデルのデフォルトコンテナ形式。", "생성된 3D 모델의 기본 컨테이너 형식입니다.", "Formato de contenedor predeterminado para modelos 3D generados.", "Format de conteneur par défaut pour les modèles 3D générés.");
            Add("Project-relative folder where generated assets are written. Empty = ", "生成资产写入的项目相对文件夹。留空 = ", "生成アセットを書き込むプロジェクト相対フォルダー。空欄 = ", "생성된 에셋을 저장할 프로젝트 기준 폴더입니다. 비워 두면 = ", "Carpeta relativa al proyecto donde se escriben los assets generados. Vacío = ", "Dossier relatif au projet où sont écrits les assets générés. Vide = ");
            Add("Uniformly scale imported models to the target size on import.", "导入时将模型统一缩放到目标大小。", "インポート時にモデルを目標サイズへ均一にスケールします。", "가져올 때 모델을 목표 크기로 균일하게 조정합니다.", "Escala uniformemente los modelos importados al tamaño objetivo.", "Met à l'échelle uniformément les modèles importés à la taille cible.");
            Add("saved ✓", "已保存 ✓", "保存済み ✓", "저장됨 ✓", "guardado ✓", "enregistré ✓"); Add("save failed", "保存失败", "保存に失敗", "저장 실패", "error al guardar", "échec de l'enregistrement"); Add("not set", "未设置", "未設定", "설정되지 않음", "no establecido", "non défini"); Add("key present ✓", "已找到密钥 ✓", "キーあり ✓", "키 있음 ✓", "clave presente ✓", "clé présente ✓"); Add("no key set", "未设置密钥", "キー未設定", "키가 설정되지 않음", "sin clave", "aucune clé définie");
            Add("Search", "搜索", "検索", "검색", "Buscar", "Rechercher"); Add("No models found. Clear the search or refresh the catalog.", "未找到模型。请清除搜索条件或刷新目录。", "モデルが見つかりません。検索条件を消すかカタログを更新してください。", "모델을 찾을 수 없습니다. 검색어를 지우거나 카탈로그를 새로 고치세요.", "No se encontraron modelos. Borra la búsqueda o actualiza el catálogo.", "Aucun modèle trouvé. Effacez la recherche ou actualisez le catalogue."); Add("Choose a model", "选择模型", "モデルを選択", "모델 선택", "Elegir un modelo", "Choisir un modèle"); Add("Saved model unavailable — choose another (", "保存的模型不可用 — 请选择其他模型（", "保存済みモデルは利用できません — 別のモデルを選択（", "저장된 모델을 사용할 수 없음 — 다른 모델을 선택하세요(", "El modelo guardado no está disponible — elige otro (", "Le modèle enregistré est indisponible — choisissez-en un autre ("); Add("Model", "模型", "モデル", "모델", "Modelo", "Modèle");
            Add("Choose a model before generating.", "生成前请选择模型。", "生成する前にモデルを選択してください。", "생성하기 전에 모델을 선택하세요.", "Elige un modelo antes de generar.", "Choisissez un modèle avant de générer."); Add("Your saved selection is preserved. Choose an available model before generating.", "已保留你保存的选择。生成前请选择可用模型。", "保存した選択は保持されています。生成する前に利用可能なモデルを選択してください。", "저장된 선택 항목이 유지됩니다. 생성하기 전에 사용 가능한 모델을 선택하세요.", "Tu selección guardada se conserva. Elige un modelo disponible antes de generar.", "Votre sélection enregistrée est conservée. Choisissez un modèle disponible avant de générer."); Add("Checking compatibility…", "正在检查兼容性…", "互換性を確認中…", "호환성 확인 중…", "Comprobando compatibilidad…", "Vérification de la compatibilité…"); Add("Compatibility check failed: ", "兼容性检查失败：", "互換性チェックに失敗しました：", "호환성 확인 실패:", "La comprobación de compatibilidad falló: ", "Échec de la vérification de compatibilité : "); Add("compatibility verified", "兼容性已验证", "互換性を確認済み", "호환성 확인됨", "compatibilidad verificada", "compatibilité vérifiée"); Add("discovered · checked before generation", "已发现 · 生成前检查", "検出済み · 生成前に確認", "검색됨 · 생성 전에 확인됨", "descubierto · comprobado antes de generar", "découvert · vérifié avant génération"); Add("bundled · checked before generation", "内置 · 生成前检查", "内蔵 · 生成前に確認", "내장됨 · 생성 전에 확인됨", "incluido · comprobado antes de generar", "intégré · vérifié avant génération"); Add("loopable", "可循环", "ループ可能", "반복 가능", "en bucle", "bouclable"); Add("license: ", "许可证：", "ライセンス：", "라이선스:", "licencia: ", "licence : "); Add("key present ✓ (shared with 2D fal)", "已找到密钥 ✓（与 2D fal 共用）", "キーあり ✓（2D fal と共有）", "키 있음 ✓(2D fal과 공유)", "clave presente ✓ (compartida con fal 2D)", "clé présente ✓ (partagée avec fal 2D)"); Add("no fal key — set it in 2D Images", "未找到 fal 密钥 — 请在 2D 图像中设置", "fal のキーがありません — 2D 画像で設定してください", "fal 키 없음 — 2D 이미지에서 설정하세요", "sin clave de fal — configúrala en Imágenes 2D", "aucune clé fal — définissez-la dans Images 2D");

            Add("MCP for Unity Setup", "MCP for Unity 设置", "MCP for Unity セットアップ", "MCP for Unity 설정", "Configuración de MCP for Unity", "Configuration de MCP for Unity");
            Add("System Requirements", "系统要求", "システム要件", "시스템 요구 사항", "Requisitos del sistema", "Configuration requise");
            Add("Installation Instructions", "安装说明", "インストール手順", "설치 안내", "Instrucciones de instalación", "Instructions d'installation");
            Add("Install UV Automatically", "自动安装 UV", "UV を自動インストール", "UV 자동 설치", "Instalar UV automáticamente", "Installer UV automatiquement");
            Add("Open Python Install Page", "打开 Python 安装页面", "Python のインストールページを開く", "Python 설치 페이지 열기", "Abrir página de instalación de Python", "Ouvrir la page d'installation de Python");
            Add("Open UV Install Page", "打开 UV 安装页面", "UV のインストールページを開く", "UV 설치 페이지 열기", "Abrir página de instalación de UV", "Ouvrir la page d'installation d'UV");
            Add("Refresh", "刷新", "更新", "새로 고침", "Actualizar", "Actualiser"); Add("Next", "下一步", "次へ", "다음", "Siguiente", "Suivant");
            Add("Configure MCP Clients", "配置 MCP 客户端", "MCP クライアントを設定", "MCP 클라이언트 구성", "Configurar clientes MCP", "Configurer les clients MCP");
            Add("Skip", "跳过", "スキップ", "건너뛰기", "Omitir", "Ignorer"); Add("Configure Selected", "配置所选客户端", "選択したクライアントを設定", "선택 항목 구성", "Configurar seleccionados", "Configurer la sélection");
            Add("Connect", "连接", "接続", "연결", "Conectar", "Connexion"); Add("Tools", "工具", "ツール", "도구", "Herramientas", "Outils"); Add("Resources", "资源", "リソース", "리소스", "Recursos", "Ressources");
            Add("Generative", "生成", "生成", "생성", "Generativo", "Génération"); Add("Deps", "依赖", "依存関係", "종속성", "Dependencias", "Dépendances"); Add("Advanced", "高级", "詳細", "고급", "Avanzado", "Avancé");
            Add("Server", "服务器", "サーバー", "서버", "Servidor", "Serveur"); Add("Client Configuration", "客户端配置", "クライアント設定", "클라이언트 구성", "Configuración del cliente", "Configuration du client"); Add("Advanced Settings", "高级设置", "詳細設定", "고급 설정", "Configuración avanzada", "Paramètres avancés");
            Add("AI Asset Generation", "AI 资产生成", "AI アセット生成", "AI 에셋 생성", "Generación de assets con IA", "Génération d'assets par IA"); Add("Script Validation", "脚本验证", "スクリプト検証", "스크립트 검증", "Validación de scripts", "Validation des scripts"); Add("EditorPrefs Manager", "EditorPrefs 管理器", "EditorPrefs マネージャー", "EditorPrefs 관리자", "Administrador de EditorPrefs", "Gestionnaire EditorPrefs");
            Add("Transport:", "传输方式：", "トランスポート：", "전송 방식:", "Transporte:", "Transport :"); Add("HTTP URL:", "HTTP URL：", "HTTP URL：", "HTTP URL:", "URL HTTP:", "URL HTTP :"); Add("API Key:", "API 密钥：", "API キー：", "API 키:", "Clave API:", "Clé API :"); Add("Get API Key", "获取 API 密钥", "API キーを取得", "API 키 가져오기", "Obtener clave API", "Obtenir la clé API");
            Add("Local Server:", "本地服务器：", "ローカルサーバー：", "로컬 서버:", "Servidor local:", "Serveur local :"); Add("Start Server", "启动服务器", "サーバーを起動", "서버 시작", "Iniciar servidor", "Démarrer le serveur"); Add("Unity Socket Port:", "Unity Socket 端口：", "Unity ソケットポート：", "Unity 소켓 포트:", "Puerto del socket de Unity:", "Port du socket Unity :"); Add("Disconnected", "未连接", "未接続", "연결 끊김", "Desconectado", "Déconnecté"); Add("Start", "启动", "開始", "시작", "Iniciar", "Démarrer");
            Add("Manual Server Launch", "手动启动服务器", "サーバーを手動起動", "서버 수동 실행", "Iniciar servidor manualmente", "Lancement manuel du serveur"); Add("Use this command to launch the server manually:", "使用以下命令手动启动服务器：", "次のコマンドでサーバーを手動起動します：", "다음 명령으로 서버를 수동 실행하세요:", "Usa este comando para iniciar el servidor manualmente:", "Utilisez cette commande pour lancer le serveur manuellement :");
            Add("Configure All Detected Clients", "配置所有检测到的客户端", "検出されたすべてのクライアントを設定", "감지된 모든 클라이언트 구성", "Configurar todos los clientes detectados", "Configurer tous les clients détectés"); Add("Per-client setup", "按客户端设置", "クライアントごとの設定", "클라이언트별 설정", "Configuración por cliente", "Configuration par client"); Add("Client:", "客户端：", "クライアント：", "클라이언트:", "Cliente:", "Client :"); Add("Not Configured", "未配置", "未設定", "구성되지 않음", "No configurado", "Non configuré"); Add("Configure", "配置", "設定", "구성", "Configurar", "Configurer"); Add("Install Skills", "安装 Skills", "Skills をインストール", "Skills 설치", "Instalar Skills", "Installer les Skills");
            Add("Manual Configuration", "手动配置", "手動設定", "수동 구성", "Configuración manual", "Configuration manuelle"); Add("Config Path:", "配置路径：", "設定パス：", "구성 경로:", "Ruta de configuración:", "Chemin de configuration :"); Add("Configuration:", "配置内容：", "設定内容：", "구성:", "Configuración:", "Configuration :"); Add("Installation Steps:", "安装步骤：", "インストール手順：", "설치 단계:", "Pasos de instalación:", "Étapes d'installation :");
            Add("Enable All", "全部启用", "すべて有効化", "모두 활성화", "Activar todo", "Tout activer"); Add("Disable All", "全部禁用", "すべて無効化", "모두 비활성화", "Desactivar todo", "Tout désactiver"); Add("Rescan", "重新扫描", "再スキャン", "다시 검색", "Volver a escanear", "Analyser à nouveau"); Add("Reconfigure Clients", "重新配置客户端", "クライアントを再設定", "클라이언트 다시 구성", "Reconfigurar clientes", "Reconfigurer les clients"); Add("Discovering tools...", "正在发现工具...", "ツールを検出中...", "도구 검색 중...", "Descubriendo herramientas...", "Détection des outils..."); Add("Discovering resources...", "正在发现资源...", "リソースを検出中...", "리소스 검색 중...", "Descubriendo recursos...", "Détection des ressources..."); Add("Project-Scoped Tools:", "项目范围工具：", "プロジェクトスコープのツール：", "프로젝트 범위 도구:", "Herramientas del proyecto:", "Outils au niveau du projet :");
            Add("UVX Path:", "UVX 路径：", "UVX パス：", "UVX 경로:", "Ruta de UVX:", "Chemin UVX :"); Add("Server Source:", "服务器源：", "サーバーソース：", "서버 소스:", "Origen del servidor:", "Source du serveur :"); Add("Debug Logging:", "调试日志：", "デバッグログ：", "디버그 로그:", "Registro de depuración:", "Journalisation de débogage :"); Add("Server Health:", "服务器健康状态：", "サーバーの状態：", "서버 상태:", "Estado del servidor:", "État du serveur :"); Add("Unknown", "未知", "不明", "알 수 없음", "Desconocido", "Inconnu"); Add("Auto-Start Server on Editor Load:", "编辑器加载时自动启动服务器：", "エディター起動時にサーバーを自動起動：", "에디터 로드 시 서버 자동 시작:", "Iniciar servidor al cargar el editor:", "Démarrer le serveur au chargement de l'éditeur :"); Add("Force Fresh Install:", "强制全新安装：", "強制的に新規インストール：", "새로 설치 강제:", "Forzar instalación limpia:", "Forcer une nouvelle installation :"); Add("Allow LAN Bind (HTTP Local):", "允许局域网绑定（本地 HTTP）：", "LAN バインドを許可（ローカル HTTP）：", "LAN 바인딩 허용(로컬 HTTP):", "Permitir enlace LAN (HTTP local):", "Autoriser la liaison LAN (HTTP local) :"); Add("Allow Insecure Remote HTTP:", "允许不安全的远程 HTTP：", "安全でないリモート HTTP を許可：", "안전하지 않은 원격 HTTP 허용:", "Permitir HTTP remoto inseguro:", "Autoriser HTTP distant non sécurisé :"); Add("Screenshots Folder:", "截图文件夹：", "スクリーンショットフォルダー：", "스크린샷 폴더:", "Carpeta de capturas:", "Dossier des captures :"); Add("Package Source:", "包源：", "パッケージソース：", "패키지 소스:", "Origen del paquete:", "Source du paquet :"); Add("Deploy", "部署", "デプロイ", "배포", "Desplegar", "Déployer"); Add("Restore", "还原", "復元", "복원", "Restaurar", "Restaurer");
            Add("Preferences", "偏好设置", "環境設定", "환경설정", "Preferencias", "Préférences"); Add("Default 3D Format:", "默认 3D 格式：", "デフォルト 3D 形式：", "기본 3D 형식:", "Formato 3D predeterminado:", "Format 3D par défaut :"); Add("Output Root:", "输出根目录：", "出力ルート：", "출력 루트:", "Raíz de salida:", "Racine de sortie :"); Add("Auto-Normalize Imported Models:", "自动规范化导入模型：", "インポートモデルを自動正規化：", "가져온 모델 자동 정규화:", "Normalizar automáticamente los modelos importados:", "Normaliser automatiquement les modèles importés :"); Add("Blender Bridge", "Blender 桥接", "Blender ブリッジ", "Blender 브리지", "Puente de Blender", "Pont Blender"); Add("Addon Socket:", "插件 Socket：", "アドオンソケット：", "애드온 소켓:", "Socket del complemento:", "Socket de l'addon :"); Add("Test Connection", "测试连接", "接続をテスト", "연결 테스트", "Probar conexión", "Tester la connexion"); Add("Sync Addon", "同步插件", "アドオンを同期", "애드온 동기화", "Sincronizar complemento", "Synchroniser l'addon"); Add("Check Updates", "检查更新", "更新を確認", "업데이트 확인", "Buscar actualizaciones", "Vérifier les mises à jour");
            Add("Optional Dependencies", "可选依赖", "オプション依存関係", "선택적 종속성", "Dependencias opcionales", "Dépendances optionnelles");
            Add("Some tool groups require optional packages. Install them to unlock additional capabilities.", "部分工具组需要可选包。安装后可解锁更多功能。", "一部のツールグループにはオプションパッケージが必要です。インストールすると追加機能を利用できます。", "일부 도구 그룹에는 선택적 패키지가 필요합니다. 설치하면 추가 기능을 사용할 수 있습니다.", "Algunos grupos de herramientas requieren paquetes opcionales. Instálalos para desbloquear funciones adicionales.", "Certains groupes d'outils nécessitent des paquets optionnels. Installez-les pour débloquer des fonctionnalités supplémentaires.");
            Add("Not available", "不可用", "利用できません", "사용할 수 없음", "No disponible", "Indisponible");
            Add("Installing UV…", "正在安装 UV…", "UV をインストール中…", "UV 설치 중…", "Instalando UV…", "Installation de UV…");
            Add("Installing uv… this can take a moment.", "正在安装 uv… 这可能需要一点时间。", "uv をインストール中…しばらくかかる場合があります。", "uv 설치 중… 잠시 걸릴 수 있습니다.", "Instalando uv… puede tardar un momento.", "Installation de uv… cela peut prendre un moment.");
            Add("Install UV Automatically", "自动安装 UV", "UV を自動インストール", "UV 자동 설치", "Instalar UV automáticamente", "Installer UV automatiquement");
            Add("Session Active ({0})", "会话活动中（{0}）", "セッション有効（{0}）", "세션 활성({0})", "Sesión activa ({0})", "Session active ({0})");
            Add("End Session", "结束会话", "セッションを終了", "세션 종료", "Finalizar sesión", "Terminer la session");
            Add("Resuming...", "正在恢复…", "再開中…", "재개 중…", "Reanudando…", "Reprise…");
            Add("No Session", "无会话", "セッションなし", "세션 없음", "Sin sesión", "Aucune session");
            Add("An API key is required for HTTP Remote. Enter one above.", "HTTP 远程连接需要 API 密钥。请在上方输入。", "HTTP Remote には API キーが必要です。上で入力してください。", "HTTP Remote에는 API 키가 필요합니다. 위에 입력하세요.", "HTTP Remote requiere una clave API. Introdúcela arriba.", "HTTP Remote nécessite une clé API. Saisissez-la ci-dessus.");
            Add("HTTP Remote URL is blocked by current security settings.", "HTTP 远程 URL 被当前安全设置阻止。", "現在のセキュリティ設定により HTTP Remote URL がブロックされています。", "현재 보안 설정에 의해 HTTP Remote URL이 차단되었습니다.", "La URL HTTP Remote está bloqueada por la configuración de seguridad actual.", "L'URL HTTP Remote est bloquée par les paramètres de sécurité actuels.");
            Add("HTTP Local URL is blocked by current security settings.", "HTTP 本地 URL 被当前安全设置阻止。", "現在のセキュリティ設定により HTTP Local URL がブロックされています。", "현재 보안 설정에 의해 HTTP Local URL이 차단되었습니다.", "La URL HTTP Local está bloqueada por la configuración de seguridad actual.", "L'URL HTTP Local est bloquée par les paramètres de sécurité actuels.");
            Add("Run this command in your shell if you prefer to start the server manually.", "如果希望手动启动服务器，请在 Shell 中运行此命令。", "サーバーを手動で起動する場合は、シェルでこのコマンドを実行してください。", "서버를 수동으로 시작하려면 셸에서 이 명령을 실행하세요.", "Ejecuta este comando en tu shell si prefieres iniciar el servidor manualmente.", "Exécutez cette commande dans votre shell si vous préférez démarrer le serveur manuellement.");
            Add("The command is not available with the current configuration.", "当前配置下无法生成该命令。", "現在の設定ではコマンドを利用できません。", "현재 구성에서는 명령을 사용할 수 없습니다.", "El comando no está disponible con la configuración actual.", "La commande n'est pas disponible avec la configuration actuelle.");
            Add("Starting…", "正在启动…", "起動中…", "시작 중…", "Iniciando…", "Démarrage…");
            Add("Stop Server", "停止服务器", "サーバーを停止", "서버 중지", "Detener servidor", "Arrêter le serveur");
            Add("No MCP resources discovered.", "未发现 MCP 资源。", "MCP リソースが見つかりません。", "MCP 리소스를 찾지 못했습니다.", "No se descubrieron recursos MCP.", "Aucune ressource MCP détectée.");
            Add("{0} of {1} resources enabled.", "已启用 {0}/{1} 个资源。", "{0}/{1} 個のリソースが有効です。", "리소스 {1}개 중 {0}개가 활성화되었습니다.", "{0} de {1} recursos habilitados.", "{0} ressource(s) sur {1} activée(s).");
            Add("No MCP tools discovered.", "未发现 MCP 工具。", "MCP ツールが見つかりません。", "MCP 도구를 찾지 못했습니다.", "No se descubrieron herramientas MCP.", "Aucun outil MCP détecté.");
            Add("{0} of {1} tools will register with connected clients.", "连接的客户端将注册 {0}/{1} 个工具。", "接続中のクライアントには {0}/{1} 個のツールが登録されます。", "연결된 클라이언트에 도구 {1}개 중 {0}개가 등록됩니다.", "Se registrarán {0} de {1} herramientas en los clientes conectados.", "{0} outil(s) sur {1} seront enregistrés auprès des clients connectés.");
            Add("Capture:", "捕获：", "キャプチャ：", "캡처:", "Captura:", "Capture :");
            Add("Max commands per batch:", "每批最大命令数：", "バッチあたりの最大コマンド数：", "배치당 최대 명령 수:", "Máximo de comandos por lote:", "Nombre maximal de commandes par lot :");
            Add("Not Configured", "未配置", "未設定", "구성되지 않음", "No configurado", "Non configuré");
            Add("Configured", "已配置", "設定済み", "구성됨", "Configurado", "Configuré");
            Add("Running", "运行中", "実行中", "실행 중", "En ejecución", "En cours");
            Add("Connected", "已连接", "接続済み", "연결됨", "Conectado", "Connecté");
            Add("Incorrect Path", "路径错误", "パスが正しくありません", "잘못된 경로", "Ruta incorrecta", "Chemin incorrect");
            Add("Communication Error", "通信错误", "通信エラー", "통신 오류", "Error de comunicación", "Erreur de communication");
            Add("No Response", "无响应", "応答なし", "응답 없음", "Sin respuesta", "Aucune réponse");
            Add("Unsupported OS", "不支持的操作系统", "サポートされていない OS", "지원되지 않는 OS", "SO no compatible", "OS non pris en charge");
            Add("Missing MCPForUnity Config", "缺少 MCPForUnity 配置", "MCPForUnity 設定がありません", "MCPForUnity 구성 누락", "Falta la configuración de MCPForUnity", "Configuration MCPForUnity manquante");
            Add("Error", "错误", "エラー", "오류", "Error", "Erreur");
            Add("Version Mismatch", "版本不匹配", "バージョン不一致", "버전 불일치", "La versión no coincide", "Incompatibilité de version");
            Add("Unknown", "未知", "不明", "알 수 없음", "Desconocido", "Inconnu");
            Add("Transport Mismatch", "传输方式不匹配", "トランスポートが一致しません", "전송 방식 불일치", "Transporte no coincidente", "Transport incompatible");
            Add("Checking...", "检查中…", "確認中…", "확인 중…", "Comprobando…", "Vérification…");
            Add("Not found - click Browse to select", "未找到 — 点击“浏览”选择", "見つかりません —「参照」をクリックして選択", "찾을 수 없음 — '찾아보기'를 클릭하여 선택", "No encontrado: haz clic en Examinar para seleccionar", "Introuvable — cliquez sur Parcourir pour sélectionner");
            Add("Configuration steps not available for this client.", "此客户端没有可用的配置步骤。", "このクライアントの設定手順はありません。", "이 클라이언트에 사용할 수 있는 구성 단계가 없습니다.", "No hay pasos de configuración disponibles para este cliente.", "Aucune étape de configuration disponible pour ce client.");
            Add("Run 'codex config edit' in a terminal\nOR open the config file at the path above", "在终端运行“codex config edit”\n或打开上方路径中的配置文件", "ターミナルで「codex config edit」を実行\nまたは上のパスの設定ファイルを開く", "터미널에서 'codex config edit' 실행\n또는 위 경로의 구성 파일 열기", "Ejecuta 'codex config edit' en una terminal\nO abre el archivo de configuración de la ruta anterior", "Exécutez « codex config edit » dans un terminal\nOU ouvrez le fichier de configuration indiqué ci-dessus");
            Add("Paste the configuration TOML", "粘贴配置 TOML", "設定 TOML を貼り付ける", "구성 TOML 붙여넣기", "Pega la configuración TOML", "Collez la configuration TOML");
            Add("Paste the TOML", "粘贴 TOML", "TOML を貼り付ける", "TOML 붙여넣기", "Pega el TOML", "Collez le TOML");
            Add("Save and restart Codex", "保存并重启 Codex", "保存して Codex を再起動", "저장하고 Codex 다시 시작", "Guarda y reinicia Codex", "Enregistrez et redémarrez Codex");
            Add("Installation Steps:", "安装步骤：", "インストール手順：", "설치 단계:", "Pasos de instalación:", "Étapes d'installation :");
            Add("No supported MCP clients detected on this machine. You can configure clients later from Tools → MCP for Unity.", "此计算机上未检测到受支持的 MCP 客户端。你可以稍后从“工具 → MCP for Unity”配置客户端。", "このコンピューターでは対応する MCP クライアントが見つかりません。後で「ツール → MCP for Unity」から設定できます。", "이 컴퓨터에서 지원되는 MCP 클라이언트를 찾지 못했습니다. 나중에 '도구 → MCP for Unity'에서 구성할 수 있습니다.", "No se detectaron clientes MCP compatibles. Puedes configurarlos más tarde desde Herramientas → MCP for Unity.", "Aucun client MCP compatible détecté. Vous pourrez les configurer plus tard depuis Outils → MCP for Unity.");
            Add("Installing UV…", "正在安装 UV…", "UV をインストール中…", "UV 설치 중…", "Instalando UV…", "Installation de UV…");
            Add("Installing uv… this can take a moment.", "正在安装 uv… 这可能需要一点时间。", "uv をインストール中…しばらくかかる場合があります。", "uv 설치 중… 잠시 걸릴 수 있습니다.", "Instalando uv… puede tardar un momento.", "Installation de uv… cela peut prendre un moment.");
            Add("Install UV Automatically", "自动安装 UV", "UV を自動インストール", "UV 자동 설치", "Instalar UV automáticamente", "Installer UV automatiquement");
            Add("✓ All requirements met! MCP for Unity is ready to use.", "✓ 所有要求均已满足！MCP for Unity 已准备就绪。", "✓ すべての要件を満たしています！MCP for Unity を使用できます。", "✓ 모든 요구 사항이 충족되었습니다! MCP for Unity를 사용할 수 있습니다.", "✓ Todos los requisitos están satisfechos. MCP for Unity está listo.", "✓ Toutes les conditions sont remplies ! MCP for Unity est prêt.");
            Add("⚠ Missing dependencies. MCP for Unity requires all dependencies to function.", "⚠ 缺少依赖项。MCP for Unity 需要所有依赖项才能运行。", "⚠ 依存関係が不足しています。MCP for Unity の実行にはすべての依存関係が必要です。", "⚠ 종속성이 없습니다. MCP for Unity를 사용하려면 모든 종속성이 필요합니다.", "⚠ Faltan dependencias. MCP for Unity necesita todas las dependencias para funcionar.", "⚠ Des dépendances manquent. MCP for Unity nécessite toutes les dépendances pour fonctionner.");
            Add("Key", "键", "キー", "키", "Clave", "Clé"); Add("Value", "值", "値", "값", "Valor", "Valeur"); Add("Type", "类型", "種類", "유형", "Tipo", "Type"); Add("Create", "创建", "作成", "생성", "Crear", "Créer"); Add("Cancel", "取消", "キャンセル", "취소", "Cancelar", "Annuler"); Add("Save changes", "保存更改", "変更を保存", "변경 사항 저장", "Guardar cambios", "Enregistrer les changements"); Add("Copy", "复制", "コピー", "복사", "Copiar", "Copier"); Add("Open", "打开", "開く", "열기", "Abrir", "Ouvrir"); Add("Browse", "浏览", "参照", "찾아보기", "Examinar", "Parcourir"); Add("Clear", "清除", "クリア", "지우기", "Borrar", "Effacer"); Add("Select", "选择", "選択", "선택", "Seleccionar", "Sélectionner"); Add("Test", "测试", "テスト", "테스트", "Probar", "Tester"); Add("Python", "Python", "Python", "Python", "Python", "Python"); Add("UV Package Manager", "UV 包管理器", "UV パッケージマネージャー", "UV 패키지 관리자", "Gestor de paquetes UV", "Gestionnaire de paquets UV"); Add("Git (optional)", "Git（可选）", "Git（任意）", "Git(선택 사항)", "Git (opcional)", "Git (facultatif)"); Add("Not Found", "未找到", "見つかりません", "찾을 수 없음", "No encontrado", "Introuvable"); Add("Available", "可用", "利用可能", "사용 가능", "Disponible", "Disponible"); Add("Installed", "已安装", "インストール済み", "설치됨", "Instalado", "Installé"); Add("Not installed", "未安装", "未インストール", "설치되지 않음", "No instalado", "Non installé"); Add("Install", "安装", "インストール", "설치", "Instalar", "Installer"); Add("Uninstall", "卸载", "アンインストール", "제거", "Desinstalar", "Désinstaller"); Add("Install All", "全部安装", "すべてインストール", "모두 설치", "Instalar todo", "Tout installer"); Add("Uninstall All", "全部卸载", "すべてアンインストール", "모두 제거", "Desinstalar todo", "Tout désinstaller"); Add("Installing...", "正在安装...", "インストール中...", "설치 중...", "Instalando...", "Installation..."); Add("Removing...", "正在卸载...", "削除中...", "제거 중...", "Eliminando...", "Suppression..."); Add("Search", "搜索", "検索", "검색", "Buscar", "Rechercher"); Add("Refresh prefs", "刷新偏好设置", "設定を更新", "환경설정 새로 고침", "Actualizar preferencias", "Actualiser les préférences");
        }

        internal static string CurrentLanguage
        {
            get { string saved = EditorPrefs.GetString(LanguagePrefKey, string.Empty); return LanguageNames.ContainsKey(saved) ? saved : DetectSystemLanguage(); }
        }

        internal static IReadOnlyList<string> DisplayNames => new List<string> { LanguageNames[English], LanguageNames[SimplifiedChinese], LanguageNames[Japanese], LanguageNames[Korean], LanguageNames[Spanish], LanguageNames[French] };
        internal static string CurrentDisplayName => GetDisplayName(CurrentLanguage);
        internal static string GetDisplayName(string language) { return LanguageNames.TryGetValue(language, out string value) ? value : LanguageNames[English]; }
        internal static string GetLanguageForDisplayName(string displayName) { foreach (var pair in LanguageNames) if (pair.Value == displayName) return pair.Key; return English; }
        internal static void SetLanguage(string language) { EditorPrefs.SetString(LanguagePrefKey, LanguageNames.ContainsKey(language) ? language : English); }
        internal static string T(string source) { if (string.IsNullOrEmpty(source) || CurrentLanguage == English) return source; return Translations.TryGetValue(CurrentLanguage, out var values) && values.TryGetValue(source, out string result) ? result : source; }

        internal static void Localize(VisualElement root)
        {
            if (root == null) return;
            Visit(root, element =>
            {
                if (element is TextElement textElement) LocalizeText(element, textElement.text, value => textElement.text = value);
                if (element is BaseField<string> field && !string.IsNullOrEmpty(field.label)) LocalizeText(element, field.label, value => field.label = value);
                if (!string.IsNullOrEmpty(element.tooltip)) LocalizeText(element, element.tooltip, value => element.tooltip = value);
            });
        }

        private static void LocalizeText(VisualElement element, string current, Action<string> setter)
        {
            if (string.IsNullOrEmpty(current)) return;
            if (!Sources.TryGetValue(element, out string source)) Sources[element] = source = current;
            else if (LastValues.TryGetValue(element, out string last) && current != last) Sources[element] = source = current;
            setter(T(source)); LastValues[element] = T(source);
        }

        private static void Visit(VisualElement element, Action<VisualElement> visitor) { visitor(element); for (int i = 0; i < element.childCount; i++) Visit(element[i], visitor); }
        private static string DetectSystemLanguage()
        {
            switch (Application.systemLanguage)
            {
                case SystemLanguage.Chinese: case SystemLanguage.ChineseSimplified: return SimplifiedChinese;
                case SystemLanguage.Japanese: return Japanese; case SystemLanguage.Korean: return Korean;
                case SystemLanguage.Spanish: return Spanish; case SystemLanguage.French: return French; default: return English;
            }
        }
        private static void Add(string source, string zh, string ja, string ko, string es, string fr)
        {
            Translations[SimplifiedChinese][source] = zh; Translations[Japanese][source] = ja; Translations[Korean][source] = ko; Translations[Spanish][source] = es; Translations[French][source] = fr;
        }
    }
}
