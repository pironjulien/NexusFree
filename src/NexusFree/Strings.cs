using System.Globalization;

namespace NexusFree;

/// <summary>
/// Texts NexusFree shows: AI-facing MCP instructions and tool descriptions are always in English (matching the other
/// Nexus MCP servers), while user-facing CLI and status/error texts are in English by default and French when the
/// Windows display language is French.
/// </summary>
internal static class Strings
{
    internal static bool French => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "fr";

    private static string T(string english, string french) => French ? french : english;

    internal static string Instructions =>
        "For any Windows operation that needs Administrator / SYSTEM elevation, use free directly with the command, binary or script suited to the requested operation. This routing depends on the privileges needed, not on a list of command names. No non-elevated attempt or other elevation method first. Check the syntax only when needed, then run it through free. Keep to the requested scope: diagnosis, repair or change. free_status is for diagnosing a failure (with a request id: that request's lines of the SYSTEM log, such as the cause of a refusal), not a routine prerequisite. SYSTEM has its own profile: use absolute paths, or as_user=true for what belongs to the user's account (winget, HKCU, the user profile). A wait timeout does not stop the command: read its state and its result with free_result and the request id of the timeout message before running it again. Cancelling a free call stops its command and the processes it started.";

    internal static string FreeDescription =>
        "Direct route for any Windows command, binary or script that needs Administrator / SYSTEM elevation, without a UAC prompt. The choice depends on the privileges needed, not on the command's name. Runs the requested operation; no non-elevated attempt and no free_status call are needed first.";

    internal static string CommandDescription =>
        "The PowerShell command to run with SYSTEM elevation, in PowerShell 7 (pwsh) when it is installed for all users, else in Windows PowerShell 5.1; it is never cmd. Call a program with & \"C:\\path\\tool.exe\" args. & is not a cmd chain (it starts a background job): use ; or if ($?). Avoid nested powershell -Command \"...$...\" (pwsh expands $ first): prefer -File or single quotes. Run a UTF-8 script without BOM with pwsh -File, not powershell.exe 5.1. The exit code is that of the last statement: an earlier error leaves it at 0 and shows under [Standard error].";

    internal static string AsUserDescription =>
        "Default false: runs as SYSTEM. true: runs elevated as the signed-in user, without any window, for what belongs to the user's account: winget, HKCU, the user profile and its files.";

    internal static string TimeoutDescription =>
        "Longest wait in seconds (default: 600). When it runs out the command keeps running (24 hours at most): free_result reads its result later. Not used when the call goes on as a background task: the task ends with the command. The wait ends earlier where the app allows less (under 3 minutes in Antigravity). Another app that gives up on the call first stops the command.";

    internal static string ResultDescription =>
        "Reads by its id the result of a free request whose wait timed out: the exit code and output once the command has ended (kept 24 hours), otherwise its state (still running, waiting, unknown). Runs nothing.";

    internal static string ResultIdDescription =>
        "The request id given by the timeout message (req-...).";

    internal static string StillRunning(string id, DateTime sinceLocal) => T(
        $"[NexusFree] Request {id} is still running (since {sinceLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}). Read it again later; do not run it a second time.",
        $"[NexusFree] La requête {id} est encore en cours (depuis {sinceLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}). La relire plus tard ; ne pas la relancer.");

    internal static string TaskRunning(string id) => T(
        $"[NexusFree] Elevated command running in the background (request {id}). Should this task be lost, read it with free_result and this id; do not run the command again.",
        $"[NexusFree] Commande élevée en cours en arrière-plan (requête {id}). Si cette tâche est perdue, la lire avec free_result et cet identifiant ; ne pas relancer la commande.");

    internal static string TaskStopping => T(
        "[NexusFree] Stop requested: waiting for the command to end.",
        "[NexusFree] Arrêt demandé : la fin de la commande est attendue.");

    internal static string UnknownTask => T(
        "Unknown or expired task: neither running nor answered. Check the actual state before running its command again.",
        "Tâche inconnue ou expirée : ni en cours ni terminée avec un résultat. Vérifier l'état réel avant de relancer sa commande.");

    internal static string StillQueued(string id) => T(
        $"[NexusFree] Request {id} is waiting for the SYSTEM task: nothing ran yet.",
        $"[NexusFree] La requête {id} attend la tâche SYSTEM : rien n'a encore été exécuté.");

    internal static string NeverTaken(string id) => T(
        $"The SYSTEM task did not take request {id}: it was taken back, nothing ran and nothing will. free_status says what the task does; the command can be sent again.",
        $"La tâche SYSTEM n'a pas pris la requête {id} : elle a été retirée, rien n'a été exécuté et rien ne le sera. free_status dit où en est la tâche ; la commande peut être renvoyée.");

    internal static string NotTakenBack(string id) => T(
        $"The SYSTEM task did not take request {id} in time, and it could not be taken back (another program holds its file): its outcome is unknown, and the command may still run. Nothing was stopped: follow it with free_result and this id before sending the command again.",
        $"La tâche SYSTEM n'a pas pris la requête {id} à temps, et elle n'a pas pu être retirée (un autre programme tient son fichier) : son issue est inconnue, et la commande peut encore s'exécuter. Rien n'a été arrêté : la suivre avec free_result et cet identifiant avant de renvoyer la commande.");

    internal static string UnknownRequest(string id) => T(
        $"No result and no running command for request {id}: unknown id, a result older than 24 hours (removed), or a SYSTEM task interrupted before it answered.",
        $"Ni résultat ni commande en cours pour la requête {id} : identifiant inconnu, résultat de plus de 24 heures (supprimé), ou tâche SYSTEM interrompue avant de répondre.");

    internal static string InvalidRequestId => T(
        "Not a NexusFree request id (req- followed by 32 hexadecimal characters).",
        "Ce n'est pas un identifiant de requête NexusFree (req- suivi de 32 caractères hexadécimaux).");

    internal static string Stopped => T(
        "Stopped at the caller's request before it ended: the command and the processes it started were ended. What it had already done is not undone.",
        "Arrêtée à la demande de l'appelant avant la fin : la commande et les processus qu'elle avait lancés ont été arrêtés. Ce qu'elle avait déjà fait n'est pas annulé.");

    internal static string LimitReached(string limit) => T(
        $"Ended by NexusFree: still running after {limit}, the longest a command may run. The command and the processes it started were ended. What it had already done is not undone.",
        $"Arrêtée par NexusFree : encore en cours après {limit}, la durée maximale d'une commande. La commande et les processus qu'elle avait lancés ont été arrêtés. Ce qu'elle avait déjà fait n'est pas annulé.");

    internal static string OutputCut(long bytes) => T(
        $"[NexusFree: output too long, its last {bytes} bytes were not kept. To have it all, redirect it to a file.]",
        $"[NexusFree : sortie trop longue, ses {bytes} derniers octets n'ont pas été gardés. Pour l'avoir en entier, la rediriger vers un fichier.]");

    internal static string StoppedBeforeStart => T(
        "Stopped at the caller's request before it started: nothing ran.",
        "Arrêtée à la demande de l'appelant avant son démarrage : rien n'a été exécuté.");

    internal static string StopUnconfirmed(string id, double seconds) => T(
        $"Stop requested, but the SYSTEM task did not confirm it within {seconds.ToString("0.###", CultureInfo.InvariantCulture)} s: request {id} may still be running. Read its state with free_result.",
        $"Arrêt demandé, mais la tâche SYSTEM ne l'a pas confirmé en {seconds.ToString("0.###", CultureInfo.InvariantCulture)} s : la requête {id} est peut-être encore en cours. Lire son état avec free_result.");

    internal static string StopNotSent(string id, string message) => T(
        $"The stop request for {id} could not be written ({message}): the command may still be running. Read its state with free_result.",
        $"La demande d'arrêt de {id} n'a pas pu être écrite ({message}) : la commande est peut-être encore en cours. Lire son état avec free_result.");

    internal static string StatusDescription =>
        "Checks that the NexusFree elevation bridge works (SYSTEM task, spool, communication) and shows the last lines of the SYSTEM log (logs\\elevation.log: request ids, exit codes, durations, causes of refusals and failures; never a command), or only those of one request. Runs nothing.";

    internal static string StatusIdDescription =>
        "Optional request id (req-...): only that request's lines of the SYSTEM log, the rotated log included.";

    internal static string ExitCodeLine(int code) => T($"[NexusFree] Exit code: {code}", $"[NexusFree] Code de sortie : {code}");

    internal static string ErrorOutputWarning => T(
        "[Warning] Exit code 0, but the command also wrote to standard error (at the end, under [Standard error]): check that every step worked.",
        "[Attention] Code de sortie 0, mais la commande a aussi écrit sur la sortie d'erreur (à la fin, sous [Sortie d'erreur]) : vérifier que chaque étape a réussi.");

    internal static string ErrorOutputHeader => T("[Standard error]", "[Sortie d'erreur]");

    /// <summary>What Windows Installer, DISM and most installers mean by 3010 and 1641, neither a plain failure.</summary>
    internal static string RestartCode(int code) => code == 3010
        ? T("[Note] 3010 usually means: succeeded, a restart is needed to finish.", "[Note] 3010 veut dire en général : réussi, un redémarrage est nécessaire pour terminer.")
        : T("[Note] 1641 usually means: succeeded, a restart was started.", "[Note] 1641 veut dire en général : réussi, un redémarrage a été lancé.");

    internal static string Interrupted(string id) => T(
        $"The SYSTEM task ended without answering request {id} (a shutdown, or the task was ended): what the command had done until then is unknown. Check the actual state before running it again.",
        $"La tâche SYSTEM s'est terminée sans répondre à la requête {id} (arrêt du PC ou de la tâche) : ce que la commande avait déjà fait est inconnu. Vérifier l'état réel avant de la relancer.");

    internal static string InvalidRequest => T("Invalid request: a field has the wrong type.", "Requête invalide : un champ n'est pas du bon type.");

    internal static string RequestFailed(string message) => T($"The request failed: {message}", $"La requête a échoué : {message}");

    internal static string ErrorLine(string error) => T($"[Error] {error}", $"[Erreur] {error}");

    internal static string UnknownTool(string name) => T($"Unknown tool: {name}", $"Outil inconnu : {name}");

    internal static string UnknownToolArgument(string name, string known) => T(
        $"unknown argument '{name}' (known: {known}). Nothing ran.",
        $"argument inconnu « {name} » (connus : {known}). Rien n'a été exécuté.");

    internal static string ToolFailed(string name, string message) => T(
        $"Tool {name} failed: {message}",
        $"Erreur d'exécution de l'outil {name} : {message}");

    internal static string UnsupportedMethod(string method) => T($"Unsupported method: {method}", $"Méthode non supportée : {method}");

    internal static string EmptyCommand => T("The command to run is empty.", "La commande à exécuter est vide.");

    internal static string SpoolMissing(string inbox) => T(
        $"NexusFree spool not found ({inbox}). Run install.ps1 -Apply once to register the SYSTEM task.",
        $"Sas NexusFree introuvable ({inbox}). Lancez install.ps1 -Apply une fois pour enregistrer la tâche SYSTEM.");

    internal static string TriggerFailed(string task, string message) => T(
        $"Could not start the task '{task}': {message}",
        $"Échec du déclenchement de la tâche '{task}' : {message}");

    internal static string Cancelled => T("Operation cancelled.", "Opération annulée.");

    internal static string NotAnObject => T("JSON answer that is not an object", "réponse JSON qui n'est pas un objet");

    internal static string Unreadable(string file, string problem) => T(
        $" The answer {file} stayed unreadable ({problem}); it is kept for diagnosis.",
        $" La réponse {file} est restée illisible ({problem}) ; elle est conservée pour diagnostic.");

    internal static string TimedOut(double seconds, string id, string detail) => T(
        $"Timed out ({seconds.ToString("0.###", CultureInfo.InvariantCulture)} s) without an answer from the SYSTEM task for request {id}. The command was not stopped: read its state and its result with free_result and this id (NexusFree.exe --result {id}); the result is kept 24 hours.{detail}",
        $"Délai dépassé ({seconds.ToString("0.###", CultureInfo.InvariantCulture)} s) sans réponse de la tâche SYSTEM pour la requête {id}. La commande n'a pas été arrêtée : lire son état et son résultat avec free_result et cet identifiant (NexusFree.exe --result {id}) ; le résultat est conservé 24 heures.{detail}");

    internal static string TaskStateName(int state) => state switch
    {
        1 => T("Disabled", "Désactivée"),
        2 => T("Queued", "En file d'attente"),
        3 => T("Ready", "Prête"),
        4 => T("Running", "En cours"),
        _ => T("Unknown", "Inconnue"),
    };

    internal static string TaskMissing => T("Not installed", "Non installée");

    internal static string TaskError(string message) => T($"Error: {message}", $"Erreur : {message}");

    internal static string RequestRefused(string owner) => T(
        $"Request refused: its file belongs to {owner}, not to the authorized account.",
        $"Requête refusée : son fichier appartient à {owner}, pas au compte autorisé.");

    internal static string UserNotSignedIn => T(
        "The user is not signed in to Windows: as_user needs their open session (locked is enough). Nothing ran.",
        "L'utilisateur n'a pas de session Windows ouverte : as_user en a besoin (verrouillée suffit). Rien n'a été exécuté.");

    internal static string NoElevatedToken => T(
        "The user's account has no elevated rights of its own (not an administrator, or Windows Administrator Protection is on): as_user cannot be used. Nothing ran.",
        "Le compte de l'utilisateur n'a pas de droits élevés à lui (pas administrateur, ou protection administrateur de Windows active) : as_user est inutilisable. Rien n'a été exécuté.");

    internal static string RequestTooOld => T(
        "Request left waiting for more than 24 hours: nothing ran. Send it again if it is still wanted.",
        "Requête restée en attente plus de 24 heures : rien n'a été exécuté. La renvoyer si elle est toujours voulue.");

    internal static string RequestWithoutCommand => T(
        "Request without a command ('command' missing or empty).",
        "Requête sans commande (champ 'command' manquant ou vide).");

    internal static string RequestUnreadable(string message) => T(
        $"Unreadable request: {message}",
        $"Requête illisible : {message}");

    internal static string ShellNotStarted(string message) => T(
        $"PowerShell could not be started: {message}",
        $"Impossible de démarrer PowerShell : {message}");
}
