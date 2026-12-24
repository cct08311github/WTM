using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Elsa.Activities.Email.Options;
using Elsa.Activities.Email.Services;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MimeKit;

namespace WalkingTec.Mvvm.Core.Test
{
    /// <summary>
    /// The mail service of the workflow Email activity is compiled against an older MailKit than the version the framework pins:
    /// sending through it must keep working.
    /// </summary>
    [TestClass]
    public class ElsaSmtpCompatibilityTest
    {
        [TestMethod]
        [Timeout(30000)]
        public async Task MailKitSmtpService_SendsOneMessage_WithThePinnedMailKit()
        {
            Assert.AreEqual(4, typeof(SmtpClient).Assembly.GetName().Version.Major, "MailKit 4.x is the version in use");

            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var received = new List<string>();
                var server = ServeOneSession(listener, received, cancel.Token);

                var options = Options.Create(new SmtpOptions
                {
                    DeliveryMethod = SmtpDeliveryMethod.Network,
                    Host = IPAddress.Loopback.ToString(),
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    SecureSocketOptions = SecureSocketOptions.None,
                    RequireCredentials = false
                });
                var message = new MimeMessage();
                message.From.Add(new MailboxAddress("from", "from@example.test"));
                message.To.Add(new MailboxAddress("to", "to@example.test"));
                message.Subject = "compatibility check";
                message.Body = new TextPart("plain") { Text = "hello from the test" };

                await new MailKitSmtpService(options, NullLogger<MailKitSmtpService>.Instance).SendAsync(message, cancel.Token);
                await server;

                CollectionAssert.Contains(received, "MAIL FROM:<from@example.test>");
                CollectionAssert.Contains(received, "RCPT TO:<to@example.test>");
                CollectionAssert.Contains(received, "Subject: compatibility check");
                CollectionAssert.Contains(received, "hello from the test");
            }
            finally
            {
                listener.Stop();
            }
        }

        /// <summary>Just enough SMTP for one message without TLS or authentication; every line of the client is recorded.</summary>
        private static async Task ServeOneSession(TcpListener listener, List<string> received, CancellationToken cancel)
        {
            using var client = await listener.AcceptTcpClientAsync(cancel);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 localhost ready");
            var data = false;
            string line;
            while ((line = await reader.ReadLineAsync(cancel)) != null)
            {
                received.Add(line);
                if (data)
                {
                    if (line == ".")
                    {
                        data = false;
                        await writer.WriteLineAsync("250 accepted");
                    }
                }
                else if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    data = true;
                    await writer.WriteLineAsync("354 go ahead");
                }
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }
                else
                {
                    await writer.WriteLineAsync("250 ok");
                }
            }
        }
    }
}
