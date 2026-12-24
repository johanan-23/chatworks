using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using ClaudeSW.Core.Agent;
using ClaudeSW.Core.Auth;
using ClaudeSW.Core.Model;
using ClaudeSW.Core.Storage;
using Xunit;

namespace ClaudeSW.Core.Tests
{
    public class FakeValidator : ICredentialValidator
    {
        public string Accept { get; set; }
        public int Calls { get; private set; }
        public Task<AuthResult> ValidateAsync(AuthCredentials c, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(c.ApiKey == Accept ? AuthResult.Success() : AuthResult.Fail("rejected"));
        }
    }

    public class AuthTests
    {
        private const string GoodKey = "sk-proj-ABCDEFGHIJKLMNOPQRSTUVWXYZ-1234";

        [Fact]
        public async Task SignInStoresValidatedKey()
        {
            var store = new MemorySecretStore();
            var p = new ApiKeyAuthProvider(store, new FakeValidator { Accept = GoodKey });
            Assert.False(p.IsSignedIn);
            var r = await p.SignInAsync("  " + GoodKey + " ", CancellationToken.None);
            Assert.True(r.Ok);
            Assert.True(p.IsSignedIn);
            Assert.Equal(GoodKey, p.GetCredentials().ApiKey);
            Assert.Equal(GoodKey, store.Load(ApiKeyAuthProvider.SecretName));
            // a new provider instance picks up the stored key
            Assert.True(new ApiKeyAuthProvider(store, null).IsSignedIn);
        }

        [Fact]
        public async Task RejectedKeyIsNotStored()
        {
            var store = new MemorySecretStore();
            var p = new ApiKeyAuthProvider(store, new FakeValidator { Accept = "other" });
            var r = await p.SignInAsync(GoodKey, CancellationToken.None);
            Assert.False(r.Ok);
            Assert.False(p.IsSignedIn);
            Assert.Null(store.Load(ApiKeyAuthProvider.SecretName));
        }

        [Fact]
        public async Task ShapeErrorsSkipNetwork()
        {
            var v = new FakeValidator { Accept = GoodKey };
            var p = new ApiKeyAuthProvider(new MemorySecretStore(), v);
            Assert.False((await p.SignInAsync("short", CancellationToken.None)).Ok);
            Assert.False((await p.SignInAsync("sk-has spaces in it 12345", CancellationToken.None)).Ok);
            Assert.Equal(0, v.Calls);
        }

        [Fact]
        public async Task SignOutDeletes()
        {
            var store = new MemorySecretStore();
            var p = new ApiKeyAuthProvider(store, null);
            await p.SignInAsync(GoodKey, CancellationToken.None);
            p.SignOut();
            Assert.False(p.IsSignedIn);
            Assert.Null(p.GetCredentials());
            Assert.Null(store.Load(ApiKeyAuthProvider.SecretName));
        }

        [Fact]
        public void HintNeverRevealsKey()
        {
            var hint = ApiKeyAuthProvider.Mask(GoodKey);
            Assert.Equal("sk-…1234", hint);
            Assert.DoesNotContain("ABCDEF", hint);
            Assert.DoesNotContain("ABCD", new AuthCredentials { ApiKey = GoodKey }.ToString());
        }

        [Fact]
        public void DpapiRoundTrip()
        {
            var dir = Path.Combine(Path.GetTempPath(), "csw-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                var s = new DpapiSecretStore(dir);
                s.Save("k", GoodKey);
                var raw = File.ReadAllBytes(Path.Combine(dir, "k.bin"));
                Assert.DoesNotContain(GoodKey, System.Text.Encoding.UTF8.GetString(raw)); // the whole key: random bytes can spell "sk"
                Assert.Equal(GoodKey, s.Load("k"));
                s.Delete("k");
                Assert.Null(s.Load("k"));
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }

        [Fact]
        public void LogRedactsKeys() =>
            Assert.Equal("key=sk-*** ok", Log.Redact("key=" + GoodKey + " ok"));
    }

    public class StorageTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "csw-conv-" + Guid.NewGuid().ToString("N"));
        public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

        [Fact]
        public void SaveListSearchRenameDelete()
        {
            var store = new ConversationStore(_dir);
            var a = new Conversation { Title = "Bracket", Updated = DateTimeOffset.UtcNow.AddMinutes(-5) };
            a.Messages.Add(ChatMessage.User(Block.OfText("make a bracket")));
            a.Messages.Add(ChatMessage.Assistant(Block.OfText("Built an L bracket 40 x 40 mm.")));
            var b = new Conversation { Title = "Plate", Updated = DateTimeOffset.UtcNow };
            b.Messages.Add(ChatMessage.User(new Block { Type = Block.TextType, Text = "<solidworks_context>bracket</solidworks_context>", UiHidden = true }, Block.OfText("plate")));
            store.Save(a);
            store.Save(b);

            var all = store.List();
            Assert.Equal(new[] { "Plate", "Bracket" }, all.ConvertAll(s => s.Title));
            Assert.Equal("Built an L bracket 40 x 40 mm.", all[1].Preview);

            // hidden context is not searchable
            var hits = store.List("bracket");
            Assert.Single(hits);
            Assert.Equal(a.Id, hits[0].Id);

            store.Rename(a.Id, "  L bracket ");
            Assert.Equal("L bracket", store.Load(a.Id).Title);
            Assert.True(store.Delete(a.Id));
            Assert.Null(store.Load(a.Id));
            Assert.Single(store.List());
        }

        [Fact]
        public void RejectsPathTraversalIds() =>
            Assert.Throws<ArgumentException>(() => new ConversationStore(_dir).Load("..\\evil"));

        [Fact]
        public void EffortFitsTheModel()
        {
            var m = new ModelInfoLite { Efforts = new[] { "low", "medium", "high", "max" } };
            Assert.Equal("high", EffortLevels.For(m, "xhigh"));
            Assert.Equal("max", EffortLevels.For(m, "max"));
            Assert.Equal("medium", EffortLevels.For(new ModelInfoLite { Efforts = new[] { "medium" } }, "low"));
            Assert.Null(EffortLevels.For(m, null));
            Assert.Null(EffortLevels.For(new ModelInfoLite(), "high"));

            const string head = "{\"type\":\"control_response\",\"response\":{\"response\":{\"models\":[";
            var listed = ClaudeCodeCli.ParseModels(head + "{\"value\":\"opus\",\"supportedEffortLevels\":[\"low\",\"max\",\"--evil\"]},{\"value\":\"haiku\"}]}}}");
            Assert.Equal(new[] { "low", "max" }, listed[0].Efforts);
            Assert.Null(listed[1].Efforts);
            Assert.Equal(EffortLevels.Common, ClaudeCodeCli.ParseModels(head + "{\"value\":\"opus\"}]}}}")[0].Efforts);
        }

        [Fact]
        public void Saved_viewport_background_survives_a_restart()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var before = new ViewportBackground { Appearance = 3, Top = 0xAA9687, Bottom = 0xD2C8C3 };
                new SettingsStore(path).Save(new Settings { SwViewportBeforeDark = before, SwColorsBeforeDark = new Dictionary<string, int> { ["115"] = 0, ["116"] = 0xFF0000 } });
                Assert.True(before.Matches(new SettingsStore(path).Load().SwViewportBeforeDark));
                Assert.False(before.Matches(null));
                Assert.Equal(0xFF0000, new SettingsStore(path).Load().SwColorsBeforeDark["116"]);
            }
            finally { File.Delete(path); }
        }

        [Fact]
        public void SettingsRoundTripAndDefaults()
        {
            var path = Path.Combine(_dir, "settings.json");
            var ss = new SettingsStore(path);
            Assert.Equal("gpt-5-mini", ss.Load().Model);
            ss.Save(new Settings { Model = "gpt-4.1", Effort = "max" });
            var s = ss.Load();
            Assert.Equal("gpt-4.1", s.Model);
            Assert.Equal("max", s.Effort);
            File.WriteAllText(path, "{\"extended_thinking\":true}");
            Assert.Equal("high", ss.Load().Effort);
            File.WriteAllText(path, "{\"extended_thinking\":false,\"effort\":\"--evil\"}");
            Assert.Null(ss.Load().Effort);
            File.WriteAllText(path, "{ not json");
            Assert.Equal("gpt-5-mini", ss.Load().Model);
        }
    }
}
