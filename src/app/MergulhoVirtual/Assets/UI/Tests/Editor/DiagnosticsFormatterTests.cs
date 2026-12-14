using System;
using System.Globalization;
using NUnit.Framework;

namespace MergulhoVirtual.UI.Tests
{
    /// <summary>
    /// The copy of the tester-build problem reporter. It has no Figma frame, so
    /// these strings are the only spec there is — pinned here so a rewording is a
    /// deliberate edit in one place. The status line is the part with logic: one
    /// test per state a tester can actually be in.
    /// </summary>
    public class DiagnosticsFormatterTests
    {
        /// <summary>16:40 UTC = 14:40 on the island.</summary>
        static readonly DateTime Now = new DateTime(2026, 11, 26, 16, 40, 0, DateTimeKind.Utc);

        static DateTime ToLocal(DateTime utc) => utc.AddHours(-2);

        static string Line(DiagnosticsStatus status) =>
            DiagnosticsFormatter.StatusLine(status, Now, ToLocal);

        static DateTime Utc(int day, int hour, int minute) =>
            new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Utc);

        // ---- Fixed copy ------------------------------------------------------

        [Test]
        public void TheSheetCopy_IsPinned()
        {
            Assert.That(DiagnosticsFormatter.Title, Is.EqualTo("Reportar problema"));
            Assert.That(DiagnosticsFormatter.NoteLabel, Is.EqualTo("O que aconteceu?"));
            Assert.That(DiagnosticsFormatter.NameLabel, Is.EqualTo("Seu nome"));
            Assert.That(DiagnosticsFormatter.ChangeNameLabel, Is.EqualTo("Alterar"));
            Assert.That(DiagnosticsFormatter.ScreenshotIncluded, Is.EqualTo("Captura de tela incluída"));
            Assert.That(DiagnosticsFormatter.ScreenshotMissing, Is.EqualTo("Sem captura de tela"));
            Assert.That(DiagnosticsFormatter.SubmitLabel, Is.EqualTo("Enviar"));
            Assert.That(DiagnosticsFormatter.CancelLabel, Is.EqualTo("Cancelar"));
        }

        [Test]
        public void TheSubmitMessage_SaysSaved_NotSent()
        {
            Assert.That(DiagnosticsFormatter.SubmittedMessage,
                Is.EqualTo("Registro salvo. Será enviado quando houver conexão."));
        }

        [Test]
        public void TheDiagnosticsAreaCopy_IsPinned()
        {
            Assert.That(DiagnosticsFormatter.SectionTitle, Is.EqualTo("Diagnóstico"));
            Assert.That(DiagnosticsFormatter.SendNowLabel, Is.EqualTo("Enviar agora"));
            Assert.That(DiagnosticsFormatter.ShareLabel, Is.EqualTo("Compartilhar arquivo"));
            Assert.That(DiagnosticsFormatter.SharingLabel, Is.EqualTo("Preparando arquivo…"));
            Assert.That(DiagnosticsFormatter.ShareFailedMessage,
                Is.EqualTo("Não foi possível compartilhar o arquivo."));
        }

        [Test]
        public void TheCaps_MatchTheRecorders()
        {
            // DiagController.MaxNoteChars / MaxTesterChars, which this assembly
            // cannot reference. A longer cap here would be silently cut there.
            Assert.That(DiagnosticsFormatter.MaxNoteLength, Is.EqualTo(1000));
            Assert.That(DiagnosticsFormatter.MaxNameLength, Is.EqualTo(80));
        }

        // ---- Name summary ----------------------------------------------------

        [Test]
        public void NameSummary_IsTheLabelAndTheName()
        {
            Assert.That(DiagnosticsFormatter.NameSummary("Ana Souza"), Is.EqualTo("Seu nome: Ana Souza"));
            Assert.That(DiagnosticsFormatter.NameSummary("  Ana  "), Is.EqualTo("Seu nome: Ana"));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("   ")]
        public void NameSummary_IsNull_WhenThereIsNoName(string name)
        {
            Assert.That(DiagnosticsFormatter.NameSummary(name), Is.Null, "null = show the field instead");
        }

        // ---- Files waiting (singular / plural) --------------------------------

        [Test]
        public void FilesWaiting_IsSingularForOne()
        {
            Assert.That(DiagnosticsFormatter.FilesWaiting(1), Is.EqualTo("1 arquivo aguardando envio"));
        }

        [TestCase(2, "2 arquivos aguardando envio")]
        [TestCase(3, "3 arquivos aguardando envio")]
        [TestCase(10, "10 arquivos aguardando envio")]
        [TestCase(1234, "1234 arquivos aguardando envio")]
        public void FilesWaiting_IsPluralOtherwise(int count, string expected)
        {
            Assert.That(DiagnosticsFormatter.FilesWaiting(count), Is.EqualTo(expected));
        }

        // ---- Status line ------------------------------------------------------

        [Test]
        public void Suspended_PointsAtTheShareButton_AndSaysNothingElse()
        {
            var status = new DiagnosticsStatus
            {
                UploadsSuspended = true,
                FilesWaiting = 7,
                LastUploadOk = false,
                LastUploadUtc = Utc(26, 16, 32),
            };

            Assert.That(Line(status), Is.EqualTo("Envio automático indisponível — use Compartilhar"));
        }

        [Test]
        public void Waiting_NeverSent()
        {
            Assert.That(Line(new DiagnosticsStatus { FilesWaiting = 3 }),
                Is.EqualTo("3 arquivos aguardando envio · Nenhum envio ainda"));
            Assert.That(Line(new DiagnosticsStatus { FilesWaiting = 1 }),
                Is.EqualTo("1 arquivo aguardando envio · Nenhum envio ainda"));
        }

        [Test]
        public void Waiting_AfterASuccessfulUpload_ShowsWhen()
        {
            var status = new DiagnosticsStatus
            {
                FilesWaiting = 2,
                FilesSent = 5,
                LastUploadOk = true,
                LastUploadUtc = Utc(26, 16, 32),
            };

            Assert.That(Line(status), Is.EqualTo("2 arquivos aguardando envio · Último envio: 14:32"));
        }

        [Test]
        public void Waiting_AfterAFailedAttempt_SaysSo()
        {
            var status = new DiagnosticsStatus
            {
                FilesWaiting = 1,
                LastUploadOk = false,
                LastUploadUtc = Utc(26, 16, 32),
            };

            Assert.That(Line(status), Is.EqualTo("1 arquivo aguardando envio · Última tentativa falhou (14:32)"));
        }

        [Test]
        public void AllSent_ShowsTheTimeOfTheLastUpload()
        {
            var status = new DiagnosticsStatus
            {
                FilesSent = 4,
                LastUploadOk = true,
                LastUploadUtc = Utc(26, 16, 32),
            };

            Assert.That(Line(status), Is.EqualTo("Tudo enviado · Último envio: 14:32"));
        }

        [Test]
        public void AllSent_WithNoRecordOfWhen_IsJustThat()
        {
            Assert.That(Line(new DiagnosticsStatus { FilesSent = 4 }), Is.EqualTo("Tudo enviado"));
        }

        [Test]
        public void NothingClosedYet_SaysThereIsNothingToSend()
        {
            Assert.That(Line(default), Is.EqualTo("Nada para enviar ainda"));
        }

        [Test]
        public void AnUploadOnAnotherDay_CarriesItsDate()
        {
            var status = new DiagnosticsStatus
            {
                FilesWaiting = 3,
                LastUploadOk = true,
                LastUploadUtc = Utc(25, 21, 5),
            };

            Assert.That(Line(status), Is.EqualTo("3 arquivos aguardando envio · Último envio: 25/11 19:05"));
        }

        [Test]
        public void TheDayIsThePhones_NotUtc()
        {
            // 01:30 UTC on the 26th is 23:30 on the 25th on the island — yesterday,
            // seen from 14:40 on the 26th.
            Assert.That(DiagnosticsFormatter.UploadTime(Utc(26, 1, 30), Now, ToLocal), Is.EqualTo("25/11 23:30"));
            // …and 02:00 UTC is midnight local: today.
            Assert.That(DiagnosticsFormatter.UploadTime(Utc(26, 2, 0), Now, ToLocal), Is.EqualTo("00:00"));
        }

        [Test]
        public void TheStatusLine_IsTheSameUnderAPortugueseCulture()
        {
            CultureInfo saved = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
                var status = new DiagnosticsStatus
                {
                    FilesWaiting = 1234,
                    LastUploadOk = true,
                    LastUploadUtc = Utc(25, 21, 5),
                };
                Assert.That(Line(status), Is.EqualTo("1234 arquivos aguardando envio · Último envio: 25/11 19:05"),
                    "no thousands separator, no culture-shaped date");
            }
            finally
            {
                CultureInfo.CurrentCulture = saved;
            }
        }

        // ---- Input hygiene ----------------------------------------------------

        [Test]
        public void NormalizeNote_TrimsAndCaps()
        {
            Assert.That(DiagnosticsFormatter.NormalizeNote(null), Is.EqualTo(""));
            Assert.That(DiagnosticsFormatter.NormalizeNote("  oi \n"), Is.EqualTo("oi"));
            Assert.That(DiagnosticsFormatter.NormalizeNote(new string('a', 1500)).Length, Is.EqualTo(1000));
        }

        [Test]
        public void NormalizeName_TrimsAndCaps()
        {
            Assert.That(DiagnosticsFormatter.NormalizeName(null), Is.EqualTo(""));
            Assert.That(DiagnosticsFormatter.NormalizeName(" Ana "), Is.EqualTo("Ana"));
            Assert.That(DiagnosticsFormatter.NormalizeName(new string('a', 200)).Length, Is.EqualTo(80));
        }

        [Test]
        public void ACap_NeverCutsAnEmojiInHalf()
        {
            // 999 letters + a two-char emoji: the cap falls between its halves.
            string note = new string('a', 999) + "🦈" + "resto";

            string capped = DiagnosticsFormatter.NormalizeNote(note);

            Assert.That(capped.Length, Is.EqualTo(999));
            Assert.That(char.IsSurrogate(capped[capped.Length - 1]), Is.False);
        }
    }
}
