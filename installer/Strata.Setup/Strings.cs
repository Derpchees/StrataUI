using System.Collections.Generic;
using System.Globalization;

namespace Strata.Setup;

/// <summary>Textos del instalador en los idiomas de Strata UI (español, inglés, portugués, francés y alemán).</summary>
internal static class Strings
{
    private static readonly Dictionary<string, string[]> Table = new()
    {
        //                         es, en, pt, fr, de
        ["Install"] = new[] { "Instalar", "Install", "Instalar", "Installer", "Installieren" },
        ["Update"] = new[] { "Actualizar", "Update", "Atualizar", "Mettre à jour", "Aktualisieren" },
        ["Uninstall"] = new[] { "Desinstalar", "Uninstall", "Desinstalar", "Désinstaller", "Deinstallieren" },
        ["Cancel"] = new[] { "Cancelar", "Cancel", "Cancelar", "Annuler", "Abbrechen" },
        ["Close"] = new[] { "Cerrar", "Close", "Fechar", "Fermer", "Schließen" },
        ["Open"] = new[] { "Abrir Strata UI", "Open Strata UI", "Abrir o Strata UI", "Ouvrir Strata UI", "Strata UI öffnen" },
        ["Change"] = new[] { "Cambiar", "Change", "Alterar", "Modifier", "Ändern" },
        ["TitleInstall"] = new[] { "Instalar Strata UI {0}", "Install Strata UI {0}", "Instalar o Strata UI {0}", "Installer Strata UI {0}", "Strata UI {0} installieren" },
        ["TitleUpdate"] = new[] { "Actualizar Strata UI a la {0}", "Update Strata UI to {0}", "Atualizar o Strata UI para {0}", "Mettre à jour Strata UI vers {0}", "Strata UI auf {0} aktualisieren" },
        ["TitleReinstall"] = new[] { "Reinstalar Strata UI {0}", "Reinstall Strata UI {0}", "Reinstalar o Strata UI {0}", "Réinstaller Strata UI {0}", "Strata UI {0} neu installieren" },
        ["TitleUninstall"] = new[] { "Desinstalar Strata UI", "Uninstall Strata UI", "Desinstalar o Strata UI", "Désinstaller Strata UI", "Strata UI deinstallieren" },
        ["Subtitle"] = new[] { "El escritorio de Windows, a tu manera.", "Your Windows desktop, your way.", "A área de trabalho do Windows, do seu jeito.", "Le bureau Windows, à votre façon.", "Der Windows-Desktop, wie Sie ihn möchten." },
        ["Installed"] = new[] { "Instalada: {0}", "Installed: {0}", "Instalada: {0}", "Installée : {0}", "Installiert: {0}" },
        ["ForMe"] = new[] { "Solo para mí", "Just for me", "Só para mim", "Pour moi uniquement", "Nur für mich" },
        ["ForAll"] = new[] { "Para todos los usuarios", "For all users", "Para todos os usuários", "Pour tous les utilisateurs", "Für alle Benutzer" },
        ["AutoStart"] = new[] { "Iniciar con Windows", "Start with Windows", "Iniciar com o Windows", "Démarrer avec Windows", "Mit Windows starten" },
        ["ContextMenu"] = new[] { "«Anclar a Inicio de Strata UI» en el menú contextual", "“Pin to Strata UI Start” in the context menu", "“Fixar no Iniciar do Strata UI” no menu de contexto", "« Épingler à l’accueil de Strata UI » dans le menu contextuel", "„An Strata UI-Start anheften“ im Kontextmenü" },
        ["DesktopIcon"] = new[] { "Acceso directo en el escritorio", "Desktop shortcut", "Atalho na área de trabalho", "Raccourci sur le bureau", "Desktopverknüpfung" },
        ["DeleteData"] = new[] { "Borrar también mi configuración y datos", "Also delete my settings and data", "Apagar também minhas configurações e dados", "Supprimer aussi mes paramètres et données", "Auch meine Einstellungen und Daten löschen" },
        ["UninstallText"] = new[] { "Se quitará Strata UI y volverá la barra de tareas de Windows.", "Strata UI will be removed and the Windows taskbar will come back.", "O Strata UI será removido e a barra de tarefas do Windows voltará.", "Strata UI sera supprimé et la barre des tâches de Windows reviendra.", "Strata UI wird entfernt und die Windows-Taskleiste kehrt zurück." },
        ["Space"] = new[] { "Espacio necesario: {0}", "Space required: {0}", "Espaço necessário: {0}", "Espace requis : {0}", "Benötigter Speicher: {0}" },
        ["NeedsAdmin"] = new[] { "Pedirá permiso de administrador", "Will ask for administrator permission", "Pedirá permissão de administrador", "Demandera l’autorisation d’administrateur", "Fragt nach Administratorrechten" },
        ["Closing"] = new[] { "Cerrando Strata UI…", "Closing Strata UI…", "Fechando o Strata UI…", "Fermeture de Strata UI…", "Strata UI wird geschlossen…" },
        ["Extracting"] = new[] { "Copiando archivos…", "Copying files…", "Copiando arquivos…", "Copie des fichiers…", "Dateien werden kopiert…" },
        ["Replacing"] = new[] { "Reemplazando la versión anterior…", "Replacing the previous version…", "Substituindo a versão anterior…", "Remplacement de la version précédente…", "Vorherige Version wird ersetzt…" },
        ["Registering"] = new[] { "Configurando Windows…", "Setting up Windows…", "Configurando o Windows…", "Configuration de Windows…", "Windows wird eingerichtet…" },
        ["Removing"] = new[] { "Quitando Strata UI…", "Removing Strata UI…", "Removendo o Strata UI…", "Suppression de Strata UI…", "Strata UI wird entfernt…" },
        ["Waiting"] = new[] { "Esperando el permiso de administrador…", "Waiting for administrator permission…", "Aguardando permissão de administrador…", "En attente de l’autorisation d’administrateur…", "Warten auf Administratorrechte…" },
        ["DoneInstall"] = new[] { "Strata UI está listo", "Strata UI is ready", "O Strata UI está pronto", "Strata UI est prêt", "Strata UI ist bereit" },
        ["DoneInstallText"] = new[] { "Se instaló la versión {0}.", "Version {0} was installed.", "A versão {0} foi instalada.", "La version {0} a été installée.", "Version {0} wurde installiert." },
        ["DoneUninstall"] = new[] { "Strata UI se desinstaló", "Strata UI was uninstalled", "O Strata UI foi desinstalado", "Strata UI a été désinstallé", "Strata UI wurde deinstalliert" },
        ["DoneUninstallText"] = new[] { "Gracias por probarlo.", "Thanks for trying it.", "Obrigado por experimentar.", "Merci de l’avoir essayé.", "Danke fürs Ausprobieren." },
        ["Failed"] = new[] { "No se pudo terminar", "Something went wrong", "Não foi possível concluir", "Impossible de terminer", "Vorgang fehlgeschlagen" },
        ["FailedText"] = new[] { "No se cambió nada. Detalles en el registro:", "Nothing was changed. Details in the log:", "Nada foi alterado. Detalhes no registro:", "Rien n’a été modifié. Détails dans le journal :", "Es wurde nichts geändert. Details im Protokoll:" },
        ["Canceled"] = new[] { "Se canceló", "Canceled", "Cancelado", "Annulé", "Abgebrochen" },
        ["CanceledText"] = new[] { "No se dio el permiso de administrador; no se cambió nada.", "Administrator permission wasn't granted; nothing was changed.", "A permissão de administrador não foi concedida; nada foi alterado.", "L’autorisation d’administrateur n’a pas été accordée ; rien n’a été modifié.", "Administratorrechte wurden nicht erteilt; es wurde nichts geändert." },
        ["NotInstalled"] = new[] { "Strata UI no está instalado.", "Strata UI isn't installed.", "O Strata UI não está instalado.", "Strata UI n’est pas installé.", "Strata UI ist nicht installiert." },
        ["NoPayload"] = new[] { "Este instalador está incompleto. Descárgalo otra vez.", "This installer is incomplete. Download it again.", "Este instalador está incompleto. Baixe-o novamente.", "Ce programme d’installation est incomplet. Téléchargez-le à nouveau.", "Dieses Installationsprogramm ist unvollständig. Bitte erneut herunterladen." },
        ["NeedsWindows11"] = new[] { "Strata UI necesita Windows 11 de 64 bits.", "Strata UI requires 64-bit Windows 11.", "O Strata UI requer o Windows 11 de 64 bits.", "Strata UI nécessite Windows 11 64 bits.", "Strata UI erfordert Windows 11 (64 Bit)." },
        ["Newer"] = new[] { "Ya está instalada una versión más nueva ({0}).", "A newer version is already installed ({0}).", "Uma versão mais nova já está instalada ({0}).", "Une version plus récente est déjà installée ({0}).", "Eine neuere Version ist bereits installiert ({0})." },
    };

    private static readonly int Lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
    {
        "es" => 0,
        "pt" => 2,
        "fr" => 3,
        "de" => 4,
        _ => 1,
    };

    public static string T(string key) => Table.TryGetValue(key, out var v) ? v[Lang] : key;

    public static string F(string key, params object[] args) => string.Format(T(key), args);
}
