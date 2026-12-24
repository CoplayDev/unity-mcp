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
