using System;
using System.Globalization;

namespace MergulhoVirtual.UI
{
    /// <summary>
    /// pt-BR copy for the tester-build problem reporter (<see cref="IDiagnostics"/>):
    /// the floating button, the report sheet and its "Diagnóstico" status line.
    ///
    /// <para>Same contract as every formatter here: plain static C#, no
    /// UnityEngine, no state, and the view never builds a user-visible string
    /// itself.</para>
    ///
    /// <para><b>None of these strings come from the V2 Figma.</b> The reporter is
    /// tester-only tooling with no frame behind it and is never drawn in a Play
    /// Store build, so the wording is ours. It is written for people who are not
    /// developers: no "upload", no "log", no file names.</para>
    /// </summary>
    public static class DiagnosticsFormatter
    {
        /// <summary>The longest note the sheet accepts — the recorder's own cap.</summary>
        public const int MaxNoteLength = 1000;

        /// <summary>The longest tester name — the recorder's own cap.</summary>
        public const int MaxNameLength = 80;

        // ---- Entry point + sheet ------------------------------------------------

        /// <summary>The floating button's accessible label, and the sheet's title.</summary>
        public const string Title = "Reportar problema";

        /// <summary>The free-text field. Optional: a screenshot alone is a report.</summary>
        public const string NoteLabel = "O que aconteceu?";

        public const string NameLabel = "Seu nome";

        /// <summary>The button that swaps the one-line name summary for the field.</summary>
        public const string ChangeNameLabel = "Alterar";

        public const string ScreenshotIncluded = "Captura de tela incluída";

        public const string ScreenshotMissing = "Sem captura de tela";

        public const string SubmitLabel = "Enviar";

        public const string CancelLabel = "Cancelar";

        /// <summary>
        /// The snackbar after "Enviar". It says SAVED, not sent, on purpose: the
        /// report is on the phone when the sheet closes and leaves whenever there
        /// is a connection, which on a beach may be hours later.
        /// </summary>
        public const string SubmittedMessage = "Registro salvo. Será enviado quando houver conexão.";

        // ---- "Diagnóstico" area -------------------------------------------------

        public const string SectionTitle = "Diagnóstico";

        public const string SendNowLabel = "Enviar agora";

        public const string ShareLabel = "Compartilhar arquivo";

        /// <summary>The share button's label while the archive is being built.</summary>
        public const string SharingLabel = "Preparando arquivo…";

        /// <summary>The snackbar when the archive could not be built or handed to
        /// the system. The recorder's own reason is a developer's string and stays
        /// in the recording.</summary>
        public const string ShareFailedMessage = "Não foi possível compartilhar o arquivo.";

        /// <summary>The server refused the recordings outright; only the share
        /// button gets them out until the next app start.</summary>
        public const string UploadsSuspended = "Envio automático indisponível — use Compartilhar";

        public const string AllSent = "Tudo enviado";

        /// <summary>Nothing has been closed yet — the first minute of a first run.</summary>
        public const string NothingToSend = "Nada para enviar ainda";

        /// <summary>Files are waiting and no upload was ever attempted.</summary>
        public const string NeverSent = "Nenhum envio ainda";

        const string Separator = " · ";

        /// <summary>
        /// The summary shown instead of the name field once a name is saved, so a
        /// repeat report is two taps. Null hides it (no name yet: show the field).
        /// </summary>
        public static string NameSummary(string name)
        {
            string cleaned = NormalizeName(name);
            return cleaned.Length == 0 ? null : NameLabel + ": " + cleaned;
        }

        /// <summary>"1 arquivo aguardando envio" / "3 arquivos aguardando envio".
        /// Plurals are an explicit branch, as everywhere in this layer.</summary>
        public static string FilesWaiting(int count)
        {
            if (count == 1) return "1 arquivo aguardando envio";
            return count.ToString(CultureInfo.InvariantCulture) + " arquivos aguardando envio";
        }

        /// <summary>
        /// When the last upload attempt ended, in the phone's time: "14:32" for
        /// today, "25/11 14:32" for any other day. Formatted by hand rather than
        /// through a culture, so the string is the same on every phone.
        /// </summary>
        public static string UploadTime(DateTime uploadUtc, DateTime nowUtc, Func<DateTime, DateTime> toLocalTime)
        {
            Func<DateTime, DateTime> local = toLocalTime ?? (d => d.ToLocalTime());
            DateTime when = local(uploadUtc);
            DateTime today = local(nowUtc);
            string time = when.ToString("HH:mm", CultureInfo.InvariantCulture);
            return when.Date == today.Date
                ? time
                : when.ToString("dd/MM", CultureInfo.InvariantCulture) + " " + time;
        }

        /// <summary>
        /// The one-line status under "Diagnóstico". In order of what the tester
        /// can act on:
        /// <list type="number">
        /// <item>uploads suspended → point at the share button, nothing else;</item>
        /// <item>files waiting → how many, then how the last attempt went
        /// (<see cref="NeverSent"/> when there was none);</item>
        /// <item>nothing waiting → <see cref="AllSent"/>, with the time when the
        /// last upload worked; <see cref="NothingToSend"/> before anything was
        /// ever closed.</item>
        /// </list>
        /// Never null: the line is always drawn.
        /// </summary>
        public static string StatusLine(
            DiagnosticsStatus status, DateTime nowUtc, Func<DateTime, DateTime> toLocalTime)
        {
            if (status.UploadsSuspended) return UploadsSuspended;

            string lastAttempt = null;
            if (status.HasUploadAttempt)
            {
                string time = UploadTime(status.LastUploadUtc, nowUtc, toLocalTime);
                lastAttempt = status.LastUploadOk
                    ? "Último envio: " + time
                    : "Última tentativa falhou (" + time + ")";
            }

            if (status.FilesWaiting > 0)
                return FilesWaiting(status.FilesWaiting) + Separator + (lastAttempt ?? NeverSent);

            if (status.HasUploadAttempt && status.LastUploadOk) return AllSent + Separator + lastAttempt;
            return status.FilesSent > 0 ? AllSent : NothingToSend;
        }

        // ---- Input hygiene ------------------------------------------------------

        /// <summary>Trimmed, capped at <see cref="MaxNoteLength"/>. Never null.</summary>
        public static string NormalizeNote(string note) => Clamp(note, MaxNoteLength);

        /// <summary>Trimmed, capped at <see cref="MaxNameLength"/>. Never null.</summary>
        public static string NormalizeName(string name) => Clamp(name, MaxNameLength);

        static string Clamp(string value, int max)
        {
            string cleaned = (value ?? "").Trim();
            if (cleaned.Length <= max) return cleaned;
            // Never cut an emoji in half: a lone surrogate is not valid text.
            int cut = char.IsHighSurrogate(cleaned[max - 1]) ? max - 1 : max;
            return cleaned.Substring(0, cut).TrimEnd();
        }
    }
}
