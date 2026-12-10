using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using Murmur.App.Core;

namespace Murmur.Tests.App
{
    public static class CoreTests
    {
        private static void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new Exception(name);
            }
        }

        private static int pressedCount;
        private static int cancelCount;

        public static int Main()
        {
            try
            {
                string baseDir = Path.Combine(Path.GetTempPath(), "murmur-core-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(baseDir);
                TestSettings(baseDir);
                TestTextReplacements();
                TestTextVocabulary();
                TestTextProtectedSpans();
                TestTextSnippetsAndCleanup();
                TestTextSelfCorrections();
                TestTechnicalTextFormatting();
                TestTextRulesPersistence(baseDir);
                TestTextEvaluation();
                Console.WriteLine("PASS: text rules, transcript cleanup, fuzzy vocabulary and bounded JSON persistence.");
                TestHistory(baseDir);
                TestLog(baseDir);
                TestDescribeLabel();
                TestCommandFor();
                Console.WriteLine("PASS: core settings, history, log, hotkey describe, autostart command.");
                TestInputSize();
                TestAutoPasteGuard();
                TestAutoPasteDelivery();
                TestDeleteFile(baseDir);
                TestHotkeyBothIds();
                Console.WriteLine("PASS: core autopaste input size, guarded target validation, history deletefile, hotkey dual ids.");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void TestSettings(string baseDir)
        {
            string path = Path.Combine(baseDir, "settings.ini");
            AppSettings settings = new AppSettings();
            settings.Hotkey = HotkeyChoice.CtrlAltSpace;
            settings.Engine = EngineMode.OnDemand;
            settings.IdleUnloadMinutes = 42;
            settings.Placement = OverlayPlacement.TopCenter;
            settings.KeepHistory = false;
            settings.HistoryLimit = 77;
            settings.AutoPaste = true;
            settings.PasteInto = PasteDestination.OriginalWindow;
            settings.EscapeCancels = false;
            settings.Save(path);
            Check(File.Exists(path), "settings file created");
            Check(!File.Exists(path + ".tmp"), "settings temp cleaned");
            AppSettings loaded = AppSettings.Load(path);
            Check(loaded.Hotkey == HotkeyChoice.CtrlAltSpace, "settings hotkey roundtrip");
            Check(loaded.Engine == EngineMode.OnDemand, "settings engine roundtrip");
            Check(loaded.IdleUnloadMinutes == 42, "settings idle roundtrip");
            Check(loaded.Placement == OverlayPlacement.TopCenter, "settings placement roundtrip");
            Check(loaded.KeepHistory == false, "settings keephistory roundtrip");
            Check(loaded.HistoryLimit == 77, "settings historylimit roundtrip");
            Check(loaded.AutoPaste == true, "settings autopaste roundtrip");
            Check(loaded.PasteInto == PasteDestination.OriginalWindow, "paste destination survives restart");
            Check(loaded.EscapeCancels == false, "settings escape roundtrip");

            AppSettings defaults = new AppSettings();
            Check(defaults.Hotkey == HotkeyChoice.CtrlSpace, "settings default hotkey");
            Check(defaults.Engine == EngineMode.UnloadWhenIdle, "settings default engine");
            Check(defaults.IdleUnloadMinutes == 60, "settings default idle");
            Check(defaults.Placement == OverlayPlacement.BottomCenter, "settings default placement");
            Check(defaults.KeepHistory == true, "settings default keephistory");
            Check(defaults.HistoryLimit == 25, "settings default historylimit");
            Check(defaults.AutoPaste == false, "settings default autopaste");
            Check(defaults.PasteInto == PasteDestination.CurrentWindow, "paste destination defaults to completion focus");
            Check(defaults.EscapeCancels == true, "settings default escape");

            string corruptPath = Path.Combine(baseDir, "corrupt.ini");
            File.WriteAllText(corruptPath, "garbage line\nHotkey=!!!\nIdleUnloadMinutes=abc\n", new UTF8Encoding(false));
            AppSettings corrupt = AppSettings.Load(corruptPath);
            Check(corrupt.Hotkey == HotkeyChoice.CtrlSpace, "settings corrupt hotkey defaults");
            Check(corrupt.IdleUnloadMinutes == 15, "settings corrupt idle defaults");
            Check(corrupt.HistoryLimit == 25, "settings corrupt limit defaults");

            string missingPath = Path.Combine(baseDir, "missing-" + Guid.NewGuid().ToString("N") + ".ini");
            AppSettings missing = AppSettings.Load(missingPath);
            Check(missing.Hotkey == HotkeyChoice.CtrlSpace, "settings missing defaults");
            Check(missing.HistoryLimit == 25, "settings missing limit defaults");
            Check(missing.Engine == EngineMode.UnloadWhenIdle && missing.IdleUnloadMinutes == 60, "fresh install sleeps after 60 minutes");

            AppSettings nullLoad = AppSettings.Load(null);
            Check(nullLoad.Hotkey == HotkeyChoice.CtrlSpace, "settings null path defaults");

            string unknownPath = Path.Combine(baseDir, "unknown.ini");
            File.WriteAllText(unknownPath, "UnknownKey=123\nHotkey=CtrlSpace\nSounds=true\nFutureKey=abc\n", new UTF8Encoding(false));
            AppSettings unknown = AppSettings.Load(unknownPath);
            Check(unknown.Hotkey == HotkeyChoice.CtrlSpace, "settings unknown keys ignored");
            Check(unknown.Engine == EngineMode.AlwaysReady && unknown.IdleUnloadMinutes == 15, "existing INI keeps legacy defaults for missing keys");
            unknown.Save(unknownPath);
            Check(!File.ReadAllText(unknownPath).Contains("Sounds="), "legacy sound setting is ignored and removed on save");

            string clampPath = Path.Combine(baseDir, "clamp.ini");
            File.WriteAllText(clampPath, "IdleUnloadMinutes=0\nHistoryLimit=9999\n", new UTF8Encoding(false));
            AppSettings clamped = AppSettings.Load(clampPath);
            Check(clamped.IdleUnloadMinutes == 1, "settings clamp low idle");
            Check(clamped.HistoryLimit == 200, "settings clamp high history");

            File.WriteAllText(clampPath, "IdleUnloadMinutes=9999\nHistoryLimit=0\n", new UTF8Encoding(false));
            AppSettings clamped2 = AppSettings.Load(clampPath);
            Check(clamped2.IdleUnloadMinutes == 240, "settings clamp high idle");
            Check(clamped2.HistoryLimit == 1, "settings clamp low history");

            File.WriteAllText(clampPath, "Engine=UnloadWhenIdle\n", new UTF8Encoding(false));
            AppSettings legacy = AppSettings.Load(clampPath);
            Check(legacy.Engine == EngineMode.UnloadWhenIdle && legacy.IdleUnloadMinutes == 15, "existing partial engine settings retain legacy duration");
        }

        private static void TestTextReplacements()
        {
            TextRules rules = new TextRules();
            rules.Replacements.Add(new ReplacementRule { From = "new", To = "fresh" });
            rules.Replacements.Add(new ReplacementRule { From = "new york", To = "NYC" });
            rules.Replacements.Add(new ReplacementRule { From = "NYC", To = "$City" });
            rules.Replacements.Add(new ReplacementRule { From = "York city", To = "overlap" });
            rules.Replacements.Add(new ReplacementRule { From = "city", To = "metro" });
            rules.Replacements.Add(new ReplacementRule { From = "next", To = "ignored", Enabled = false });
            rules.Replacements.Add(new ReplacementRule { From = "ignore me", To = "" });
            rules.Replacements.Add(new ReplacementRule { From = "literal", To = "  exact  spacing !  " });
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("NEW YORK city, New, NYC, Newark, next, ignore me please.") ==
                "NYC metro, fresh, $City, Newark, next, please.", "replacements are whole-word, longest first, left-to-right and do not re-match");
            Check(pipeline.Apply("newish renew new's new_york ønew newé") ==
                "newish renew new's new_york ønew newé", "replacements do not match parts of words, contractions or identifiers");
            Check(pipeline.Apply("literal") == "  exact  spacing !  ", "replacement output keeps its exact spacing");
            rules.Replacements[0].To = "changed";
            Check(pipeline.Apply("new") == "fresh", "pipeline owns a snapshot of the rules");
        }

        private static void TestTextVocabulary()
        {
            TextRules rules = new TextRules();
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana Labs" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Whare" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Place" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Dork" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "JetBrains", SoundsLike = new string[] { "jet brains" }, Enabled = false });
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("pytorch, pie torch, kubernetis, grafana lobs; jet brains") ==
                "PyTorch, pie torch, Kubernetes, Grafana Labs; jet brains", "vocabulary casing, single and multi-word fuzzy matching, word count and disabled rule");
            Check(pipeline.Apply("where plice dorke kubernationzzzz tubernetes kubernetisé kubernetis_cli grafana, lobs") ==
                "where plice dorke kubernationzzzz tubernetes kubernetisé kubernetis_cli Grafana, lobs",
                "fuzzy rejects common source and target words, short targets, excess distance, unequal Soundex, and partial or interrupted words");
            rules.Vocabulary[0].SoundsLike = new string[] { "pie torch" };
            rules.Replacements.Add(new ReplacementRule { From = "pytorch project", To = "PyTorch repo" });
            rules.FuzzyVocabulary = false;
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("PIE TORCH project, pytorch, kubernetis, pypytorch") ==
                "PyTorch repo, PyTorch, kubernetis, pypytorch", "explicit aliases cross word counts, feed replacements and work without fuzzy matching");
            rules.FuzzyVocabulary = true;
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetos" });
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("kubernetis KUBERNETOS") == "kubernetis Kubernetos", "equal fuzzy scores preserve the input and exact casing wins");

            rules = new TextRules();
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetiss" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            Check(new TextPipeline(rules).Apply("kubernetis") == "kubernetis", "normalized scores less than 0.05 apart are ambiguous");
            rules.Vocabulary[0].Term = "Kubernetoss";
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes" });
            Check(new TextPipeline(rules).Apply("kubernetis") == "Kubernetes", "a clear winner survives duplicate entries");

            rules = TechnicalVocabulary();
            pipeline = new TextPipeline(rules);
            string[] ordinary = {
                "We placed the modern cabinet by the window, then walked toward the garden.",
                "The economy changed as the market recovered and more people started to travel.",
                "She heard a rumor about a packet in the purple basket by the door.",
                "Each parent kept the room warm and brought a torch for the walk home.",
                "We should post the sequel and collect the work in the morning."
            };
            foreach (string sentence in ordinary)
                Check(pipeline.Apply(sentence) == sentence, "technical vocabulary preserves ordinary text: " + sentence);
            Check(pipeline.Apply("kubernetis, postgress sequel, pie torch") == "Kubernetes, PostgreSQL, PyTorch",
                "a close phonetic match and explicit sounds-like entries resolve technical terms");
            Check(pipeline.Apply("Kubectl uses NPM and ios. KUBECTL calls api.") == "kubectl uses npm and iOS. kubectl calls API.",
                "display casing wins at either sentence start and preserves internal case and acronyms");
            Check(pipeline.Apply("Um, kubectl uses api.") == "kubectl uses API.", "display casing wins after filler removal");
            Check(pipeline.Apply("pytorchs kubernetess mur murs murmurs apis kubectlS") ==
                "pytorchs kubernetess mur murs Murmurs APIs kubectlS", "simple plurals retain s and unsupported plurals stay untouched");
            Check(pipeline.Apply("kubernetes's PYTORCH’S PyTorch's kubectl's") == "Kubernetes's PyTorch’s PyTorch's kubectl's",
                "possessives retain their apostrophe style and append lowercase s");
            Check(pipeline.Apply("kubernetis; kubernetis, `code` kubernetis; kubernetis; pie torch") ==
                "Kubernetes; Kubernetes, `code` Kubernetes; kubernetis; PyTorch", "fuzzy cap spans the whole transcript and excludes explicit aliases");

            rules.Vocabulary.Add(new VocabularyRule { Term = "Econamy" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Modarn Zarmur" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Anyth Ong" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kana", SoundsLike = new string[] { "kah nah" } });
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("economy, modern zarrmur, anyth ing, kanah; kah nah") ==
                "economy, modern zarrmur, anyth ing, kanah; Kana", "common words block fuzzy changes and short terms require an explicit alias");
            Check(pipeline.Apply("grafanna labs") == "grafanna labs", "unconfigured phrases remain untouched");
            rules.Vocabulary.Add(new VocabularyRule { Term = "Grafana Project" });
            Check(new TextPipeline(rules).Apply("grafanna project") == "Grafana Project",
                "a non-common phrase can preserve a common component while correcting another word");

            rules.Vocabulary.Add(new VocabularyRule { Term = "WASAPI" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "MicLevelMeter.cs", SoundsLike = new[] { "miclevermeter.cs", "mic level meter dot cs" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "sherpa-onnx", SoundsLike = new[] { "sherpa onyx" } });
            rules.Replacements.Add(new ReplacementRule { From = "readme.txt", To = "README.md" });
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("Wasapi or wasapi, with Sherpa Onyx and miclevermeter.cs.") ==
                "WASAPI or WASAPI, with sherpa-onnx and MicLevelMeter.cs.", "casing and explicit aliases work with technical terms");
            Check(pipeline.Apply("open mic level meter dot cs or readme.txt.") == "open MicLevelMeter.cs or README.md.",
                "spoken filename aliases and exact replacements work");
            const string similar = "kubernetis.cs .kubernetis .miclevermeter.cs old.miclevermeter.cs miclevermeter.cs.bak docs/readme.txt \"miclevermeter.cs\" `readme.txt`";
            Check(pipeline.Apply(similar) == similar, "fuzzy and partial explicit filename matches stay protected");
        }

        private static TextRules TechnicalVocabulary()
        {
            TextRules rules = new TextRules();
            foreach (string term in new string[] { "Kubernetes", "Murmur", "Parakeet", "Vulkan", "OAuth", "kubectl", "npm", "iOS", "API" })
                rules.Vocabulary.Add(new VocabularyRule { Term = term });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PostgreSQL", SoundsLike = new string[] { "postgress sequel" } });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch", SoundsLike = new string[] { "pie torch" } });
            return rules;
        }

        private static void TestTextProtectedSpans()
        {
            TextRules rules = TechnicalVocabulary();
            foreach (string term in new string[] { "Localhost", "Example", "Usr", "Src", "Config", "PM", "MAY", "ABC1234", "Project",
                "MURMURCLIENT", "KUBERNETES_CLIENT", "KUBERNETESCONFIG", "PYTORCHMODEL", "KUBECTLCLIENT", "4096", "07:30", "2026-12-10" })
                rules.Vocabulary.Add(new VocabularyRule { Term = term });
            rules.Replacements.Add(new ReplacementRule { From = "kubernetes", To = "changed" });
            for (int i = 0; i < 1950; i++)
                rules.Vocabulary.Add(new VocabularyRule { Term = "Technical" + (char)('a' + i / (26 * 26)) +
                    (char)('a' + i / 26 % 26) + (char)('a' + i % 26) });
            TextPipeline pipeline = new TextPipeline(rules);
            string[] corpus = {
                @"C:\src\kubernetis\config.cs /usr/local/kubernetis ./pytorch ~/kubernetes ../../config src/project/kubernetis.cs C:\ ./ ~/",
                @"\\server\pytorch 'C:\my project\pytorch' ""/usr/my project/kubernetis""",
                "https://example.com/kubernetis http://localhost:3000/pytorch www.example.com/pytorch example.com/kubernetis",
                "pytorch@example.com pytorch!tag@example.com postgress.sequel+config@example.org",
                "--pytorch --kubernetis --config=kubernetis murmurClient kubernetes_client kubernetesConfig PyTorchModel _pytorch",
                "abc1234 8c0ffee 0xabc1234 4096 07:30 2026-12-10 2026-12-10T07:30:00Z 3:45 pm 7 p.m. May 5 5 May",
                "`kubernetis` ``pytorch  um um !`` \"pie torch  kubernetes\" 'pytorch' “kubernetis” ‘it's pytorch’",
                "“Tuesday, sorry, Wednesday” `4096, no, 8192` \"Um, um, PyTorch.\""
            };
            foreach (string line in corpus)
                Check(pipeline.Apply(line) == line, "protected text passes through unchanged: " + line);
            Check(pipeline.Apply("`pytorch` kubernetis, pie torch, kubernetes \"um um\"") ==
                "`pytorch` changed, PyTorch, changed \"um um\"", "explicit rules and fuzzy matching still apply outside protected spans");
        }

        private static void TestTextSnippetsAndCleanup()
        {
            TextRules rules = new TextRules();
            const string expansion = "  Thanks,  \r\nAlex!\n";
            rules.Snippets.Add(new SnippetRule { Trigger = "my signature", Text = expansion });
            rules.Snippets.Add(new SnippetRule { Trigger = "disabled snippet", Text = "expand", Enabled = false });
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("  MY SIGNATURE .?!  ") == expansion, "snippet preserves verbatim multiline output");
            Check(pipeline.Apply("please add my signature.") == "please add my signature.", "snippet only matches a whole transcript");
            Check(pipeline.Apply("um, my signature.") == "my signature.", "snippet matching precedes cleanup");
            Check(pipeline.Apply("disabled snippet.") == "disabled snippet.", "disabled snippets do not expand");
            Check(pipeline.Apply("Um, uh, i i I think the the answer is is that that had had was was good  .") ==
                "I think the answer is is that that had had was good.", "fillers, stutters, allowlisted doubles, spacing and capitalisation");
            Check(pipeline.Apply("erm, er, ah, uhm, hmm, mm, all aboard; human summer hammer umami, no, Wednesday.") ==
                "all aboard; human summer hammer umami, no, Wednesday.", "all specified fillers are removed only as individual words");
            Check(pipeline.Apply("That that that I I, I think.") == "That that I think.", "allowlisted doubles are preserved across whitespace and commas");
            Check(pipeline.Apply("that, that") == "that, that", "an allowlisted comma-separated double retains its comma");
            Check(pipeline.Apply("which is, which is pretty good") == "which is pretty good", "comma-separated phrase repeats collapse");
            Check(pipeline.Apply("we need to we need to, which is which is which is fine.") == "we need to, which is fine.",
                "two- and three-word phrases collapse across runs");
            Check(pipeline.Apply("we need to we  need to.") == "we need to.", "phrase repeats permit varying horizontal whitespace");
            Check(pipeline.Apply("I- I- I know wh- what, and- and- and re- really.") == "I know what, and really.",
                "hyphen stutters collapse only for matching prefixes");
            Check(pipeline.Apply("we need to, we need to; wh- when wo- there, state-of-the-art.") ==
                "we need to; when wo- there, state-of-the-art.", "comma-separated three-word repeats collapse and unrelated fragments stay");
            Check(pipeline.Apply("we need to; we need to. Go. Go.") == "we need to; we need to. Go. Go.",
                "repeat collapse leaves semicolons and sentence breaks alone");
            Check(pipeline.Apply("Um, hmm.") == "", "filler-only speech leaves no stray punctuation");
            Check(pipeline.Apply("Uh-oh, summer!") == "Uh-oh, summer!", "filler cleanup preserves hyphenated words");
            rules.RemoveFillers = false;
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("Um, I I  think  !") == "Um, I I think!", "cleanup toggle preserves speech while tidying whitespace");
            rules.Verbatim = true;
            pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("  Um, I I think .  ") == "  Um, I I think .  " &&
                pipeline.Apply(" MY SIGNATURE! ") == " MY SIGNATURE! " && pipeline.Apply(null) == null, "verbatim bypasses every pass");
        }

        private static void TestTextSelfCorrections()
        {
            TextRules rules = new TextRules();
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("ship it on Tuesday, sorry, Wednesday") == "ship it on Wednesday", "self-correction with weekday names");
            Check(pipeline.Apply("set it to 4096, no, 8192") == "set it to 8192", "self-correction with integers");
            Check(pipeline.Apply("set it to twenty-one, no wait, twenty-two") == "set it to twenty-two", "self-correction with number words");
            Check(pipeline.Apply("set it to one hundred, no, two hundred") == "set it to two hundred", "self-correction replaces the whole spoken number");
            Check(pipeline.Apply("set it to four thousand and ninety-six, no, 8192") == "set it to 8192", "self-correction accepts mixed number forms");
            Check(pipeline.Apply("send it in March, I mean, April") == "send it in April", "self-correction with month names");
            Check(pipeline.Apply("send it to Alice, actually, Bob") == "send it to Bob", "self-correction with capitalized words");
            Check(pipeline.Apply("ship Tuesday, no, Wednesday, sorry, Thursday") == "ship Thursday", "chained corrections keep the final item");
            Check(pipeline.Apply("Let's ship it on Tuesday. Sorry, Wednesday.") == "Let's ship it on Wednesday.",
                "a weekday correction can span a sentence break");
            Check(pipeline.Apply("Send it in March. I mean, April! Call Alice. No, Bob.") == "Send it in April! Call Bob.",
                "short month and name corrections keep the correction sentence's punctuation");
            Check(pipeline.Apply("Set it to one hundred. No, two hundred and five.") == "Set it to one hundred. No, two hundred and five.",
                "cross-sentence correction replies have a three-word limit");
            Check(pipeline.Apply("Set it to 4096. No, two hundred five.") == "Set it to two hundred five.",
                "a cross-sentence numeric correction accepts a short spoken number");
            Check(pipeline.Apply("Set it to 4096, no wait, actually 8192.") == "Set it to 8192." &&
                pipeline.Apply("Choose Alice, no wait, actually, Bob.") == "Choose Bob.", "compound cues accept an optional comma after actually");
            string[] untouched = {
                "No, I think that's right", "there is no way, actually", "I mean, it works",
                "ship it on Tuesday sorry Wednesday", "ship it on Tuesday, sorry Wednesday",
                "set it to Tuesday, no, 8192", "set it to 12:30, no, 13:30", "use 12/10/2026, no, 12/11/2026",
                "choose Alice, actually, BobClient", "choose \"Alice\", actually, Bob", "use --fast, no, --slow",
                "ship on Tuesday, sorry, Wednesday 10", "this is fine, I mean, it works",
                "That's fine. No, I disagree.", "We met on Tuesday. Sorry, I was late.",
                "We'll ship on Tuesday. No, Wednesday works better.", "Let's ship on Tuesday. No, April.",
                "Did you call Alice? No, Bob.", "Call Alice, no wait, Actually Bob is taking the call.",
                "Set it to 12:30. No, 13:30.", "`Ship on Tuesday. Sorry, Wednesday.`", "Open sample.cs. No, test.cs."
            };
            foreach (string line in untouched)
                Check(pipeline.Apply(line) == line, "unsafe self-correction stays untouched: " + line);
            rules.FixSelfCorrections = false;
            Check(new TextPipeline(rules).Apply("um, Tuesday, sorry, Wednesday") == "Tuesday, sorry, Wednesday",
                "self-correction can be disabled independently of filler removal");
            rules.FixSelfCorrections = true;
            rules.RemoveFillers = false;
            Check(new TextPipeline(rules).Apply("um, Tuesday, sorry, Wednesday") == "um, Tuesday, sorry, Wednesday",
                "filler removal must be enabled for self-correction");
        }

        private static void TestTechnicalTextFormatting()
        {
            TextRules rules = new TextRules();
            TextPipeline pipeline = new TextPipeline(rules);
            Check(pipeline.Apply("Use localhost 3000, then localhost 8000.") == "Use localhost:3000, then localhost:8000.",
                "localhost ports are joined by colons");
            Check(pipeline.Apply("Email alex.smith at example.com. Then mail ops_team at mail.example.co.uk.") ==
                "Email alex.smith@example.com. Then mail ops_team@mail.example.co.uk.", "email formatting accepts a dotted domain and a single local token");
            Check(pipeline.Apply("Send it to qa-1 at example.dev. test at example.org") ==
                "Send it to qa-1@example.dev. test@example.org", "email formatting recognizes recipient context and a standalone address");
            Check(pipeline.Apply("Open example dot com, sample dot org or demo dot io.") == "Open example.com, sample.org or demo.io.",
                "a spoken dot and known suffix join the immediately preceding domain label");
            Check(pipeline.Apply("Email alex at example dot com.") == "Email alex at example.com.",
                "email formatting requires the input domain to already contain a dot");

            string[] untouched = {
                "I live at home.com.", "Meet me at the office.", "Send the changelog to the team at example.com.",
                "Email Alex at example.com.", "Email alex at example.invalid.", "Email alex at -example.com.",
                "Open dot com.", "Use example dot unknown, and type slash or underscore.",
                "Run the kubectl apply.", "localhost 3000ms or localhost 3,000 or localhost 3000.5",
                "`localhost 3000` \"email alex at example.com\" 'example dot com'",
                "Use alex@example.com, localhost:3000, and https://example.com."
            };
            foreach (string line in untouched)
                Check(pipeline.Apply(line) == line, "technical formatting preserves ambiguous or protected text: " + line);

            rules.Replacements.Add(new ReplacementRule { From = "endpoint", To = "localhost 3000" });
            Check(new TextPipeline(rules).Apply("Use endpoint and localhost 8000.") == "Use localhost 3000 and localhost:8000.",
                "technical formatting preserves literal replacement output");
            rules.FormatTechnicalText = false;
            const string spoken = "Email alex at example.com and open localhost 3000 or example dot com.";
            Check(new TextPipeline(rules).Apply(spoken) == spoken, "technical formatting can be disabled independently");
            rules.FormatTechnicalText = true;
            rules.Verbatim = true;
            Check(new TextPipeline(rules).Apply(spoken) == spoken, "verbatim mode bypasses technical formatting");
        }

        private static void TestTextEvaluation()
        {
            string evaluation = File.ReadAllText(Path.Combine("tools", "spikes", "eval", "take1.md"));
            string verbatim = EvaluationLine(evaluation, "## Verbatim reference");
            string reference = EvaluationLine(evaluation, "## Clean reference");
            string checklist = EvaluationLine(evaluation, "## Term checklist");
            TextRules rules = new TextRules();
            foreach (string term in checklist.Split(new string[] { ", " }, StringSplitOptions.None))
                rules.Vocabulary.Add(new VocabularyRule { Term = term });
            Check(rules.Vocabulary.Count == 22, "eval vocabulary includes the 22 checklist terms");
            rules.Vocabulary.Add(new VocabularyRule { Term = "API" });
            rules.Vocabulary.Add(new VocabularyRule { Term = "sherpa-onnx", SoundsLike = new[] { "sherpa onyx" } });
            foreach (VocabularyRule rule in rules.Vocabulary)
            {
                switch (rule.Term)
                {
                    case "Murmur": rule.SoundsLike = new[] { "merma" }; break;
                    case "GitHub Actions": rule.SoundsLike = new[] { "git hub actions" }; break;
                    case "Claude Code": rule.SoundsLike = new[] { "clued code" }; break;
                    case "MicLevelMeter.cs": rule.SoundsLike = new[] { "miclevermeter.cs", "mic level meter dot cs", "miclevelmeter dot cs" }; break;
                    case "transcribe.cpp": rule.SoundsLike = new string[] { "transcribe dot cpp" }; break;
                    case "GTX 1660 Ti": rule.SoundsLike = new string[] { "gtx sixteen sixty ti" }; break;
                    case "PostgreSQL": rule.SoundsLike = new[] { "postgress sequel" }; break;
                    case "Next.js": rule.SoundsLike = new string[] { "next js" }; break;
                    case "localhost:3000": rule.SoundsLike = new string[] { "localhost three thousand" }; break;
                    case "PyTorch": rule.SoundsLike = new[] { "pie torch" }; break;
                    case "requirements.txt": rule.SoundsLike = new string[] { "requirements dot txt" }; break;
                    case "4096": rule.SoundsLike = new string[] { "four thousand and ninety six" }; break;
                    case "16,000": rule.SoundsLike = new string[] { "sixteen thousand" }; break;
                    case "300 milliseconds": rule.SoundsLike = new string[] { "three hundred milliseconds" }; break;
                    case "team@example.com": rule.SoundsLike = new string[] { "team at example dot com" }; break;
                }
            }
            TextPipeline pipeline = new TextPipeline(rules);
            string result = pipeline.Apply(verbatim);
            Check(result.Contains("tuesday sorry Wednesday"), "the punctuation-free eval reference retains the unpunctuated correction");

            string punctuated = pipeline.Apply(verbatim.Replace("tuesday sorry wednesday", "tuesday, sorry, wednesday"));
            Check(punctuated.Contains("Wednesday") && punctuated.IndexOf("Tuesday", StringComparison.OrdinalIgnoreCase) < 0,
                "eval correction keeps Wednesday when cue commas are present");

            string spike = File.ReadAllText(Path.Combine("docs", "TRANSCRIBE-CPP-SPIKE.md"));
            string raw = EvaluationLine(spike, "### 6.1 `cohere-transcribe-2.0`");
            Check(raw.StartsWith("> ", StringComparison.Ordinal), "Cohere eval fixture contains a transcript");
            raw = raw.Substring(2);
            result = pipeline.Apply(raw);
            Console.WriteLine("Eval take 1 (Cohere Transcribe 2.0, clean): " + result);
            foreach (string term in new[] { "WASAPI", "MicLevelMeter.cs", "sherpa-onnx", "localhost:3000", "Wednesday" })
                Check(result.Contains(term), "Cohere eval contains " + term);
            Check(result.IndexOf("Tuesday", StringComparison.OrdinalIgnoreCase) < 0, "Cohere eval drops the corrected weekday");
            Check(result.IndexOf("which is, which is", StringComparison.OrdinalIgnoreCase) < 0, "Cohere eval drops the comma-separated repeat");
            Check(result.Contains("run the kubectl apply") && result.Contains("the team at example.com"),
                "Cohere eval preserves original wording and the prose domain reference");

            string[] referenceWords = NormalizeEvaluationWords(reference);
            int before = WordDistance(referenceWords, NormalizeEvaluationWords(raw));
            int after = WordDistance(referenceWords, NormalizeEvaluationWords(result));
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Normalised clean WER: {0:P2} ({1}/{2}) before, {3:P2} ({4}/{2}) after.",
                (double)before / referenceWords.Length, before, referenceWords.Length, (double)after / referenceWords.Length, after));
            Check(after < before, "pipeline improves the Cohere eval's normalised clean WER");
        }

        private static string EvaluationLine(string markdown, string heading)
        {
            int start = markdown.IndexOf(heading, StringComparison.Ordinal);
            Check(start >= 0, "missing eval heading " + heading);
            return markdown.Substring(start).Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[1];
        }

        private static string[] NormalizeEvaluationWords(string text)
        {
            // Match the spike's raw normalization for the English fixture.
            text = Regex.Replace(text.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\''), @"(?<=\d),(?=\d{3}\b)", "");
            return Regex.Split(text, "[^a-z0-9']+").Where(word => word.Length > 0).ToArray();
        }

        private static int WordDistance(string[] reference, string[] hypothesis)
        {
            int[] row = new int[hypothesis.Length + 1];
            for (int j = 0; j <= hypothesis.Length; j++) row[j] = j;
            for (int i = 1; i <= reference.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                for (int j = 1; j <= hypothesis.Length; j++)
                {
                    int previous = row[j];
                    int substitution = diagonal + (reference[i - 1] == hypothesis[j - 1] ? 0 : 1);
                    row[j] = Math.Min(substitution, Math.Min(previous, row[j - 1]) + 1);
                    diagonal = previous;
                }
            }
            return row[hypothesis.Length];
        }

        private static void TestTextRulesPersistence(string baseDir)
        {
            string path = Path.Combine(baseDir, "text-rules.json");
            TextRules defaults = TextRules.Load(path);
            Check(defaults.RemoveFillers && defaults.FixSelfCorrections && defaults.FuzzyVocabulary && defaults.FormatTechnicalText && !defaults.Verbatim &&
                defaults.Replacements.Count == 0, "missing word rules use defaults");
            File.WriteAllText(path, "{broken", new UTF8Encoding(false));
            TextRules corrupt = TextRules.Load(path);
            Check(corrupt.RemoveFillers && corrupt.FixSelfCorrections && corrupt.FuzzyVocabulary && corrupt.FormatTechnicalText && !corrupt.Verbatim &&
                corrupt.Snippets.Count == 0, "corrupt word rules use defaults");
            File.WriteAllText(path, "{\"Vocabulary\":[{\"Term\":\"PyTorch\"}],\"Snippets\":null}", new UTF8Encoding(false));
            TextRules partial = TextRules.Load(path);
            Check(partial.RemoveFillers && partial.FixSelfCorrections && partial.FuzzyVocabulary && partial.FormatTechnicalText && partial.Snippets.Count == 0 &&
                new TextPipeline(partial).Apply("pytorch") == "PyTorch", "partial word rules retain default booleans and enabled entries");

            TextRules rules = new TextRules { RemoveFillers = false, FixSelfCorrections = false, FuzzyVocabulary = false,
                FormatTechnicalText = false, Verbatim = true };
            rules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur", Enabled = false });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PyTorch", SoundsLike = new string[] { "pie torch" } });
            rules.Snippets.Add(new SnippetRule { Trigger = "signature", Text = "Thanks,\n\"Alex\" 🐦" });
            rules.Save(path);
            TextRules loaded = TextRules.Load(path);
            Check(!loaded.RemoveFillers && !loaded.FixSelfCorrections && !loaded.FuzzyVocabulary && !loaded.FormatTechnicalText && loaded.Verbatim,
                "word rules roundtrip flags");
            Check(loaded.Replacements[0].From == "murmur app" && loaded.Replacements[0].To == "Murmur" &&
                !loaded.Replacements[0].Enabled && loaded.Vocabulary[0].SoundsLike[0] == "pie torch" &&
                loaded.Snippets[0].Text == rules.Snippets[0].Text, "word rules roundtrip all three collections and preserve text");
            Check(File.ReadAllText(path).Contains("\"_help\"") && Directory.GetFiles(baseDir, "text-rules.json.*.tmp").Length == 0,
                "atomic save includes editing help and clears the staging file");

            string overlongPhrase = new string('a', 201);
            string overlongSnippet = new string('x', 4001);
            StringBuilder oversized = new StringBuilder("{\"Replacements\":[");
            oversized.Append("{\"From\":\"").Append(overlongPhrase).Append("\",\"To\":\"oversized\"},");
            for (int i = 0; i < 2000; i++) oversized.Append("{\"From\":\"phrase\",\"To\":\"word\"},");
            oversized.Append("{\"From\":\"outside cap\",\"To\":\"word\"}],\"Vocabulary\":[{\"Term\":\"")
                .Append(overlongPhrase).Append("\"}],\"Snippets\":[{\"Trigger\":\"example\",\"Text\":\"")
                .Append(overlongSnippet).Append("\"}]}");
            File.WriteAllText(path, oversized.ToString(), new UTF8Encoding(false));
            TextRules capped = TextRules.Load(path);
            Check(capped.Replacements.Count == 1999 && capped.Vocabulary.Count == 0 && capped.Snippets.Count == 0,
                "word rules cap entry count and ignore oversized fields");
        }

        private static void TestHistory(string baseDir)
        {
            string path = Path.Combine(baseDir, "history.dat");
            TranscriptHistory history = new TranscriptHistory(path, 3);
            Check(history.Items.Count == 0, "history empty start");
            Check(history.Limit == 3, "history limit ctor");
            history.Add("");
            Check(history.Items.Count == 0, "history ignore empty");
            history.Add("   ");
            Check(history.Items.Count == 0, "history ignore whitespace");
            history.Add(null);
            Check(history.Items.Count == 0, "history ignore null");
            history.Add("first");
            history.Add("second");
            history.Add("third");
            Check(history.Items.Count == 3, "history add 3");
            Check(history.Items[0].Text == "third", "history newest first");
            Check(history.Items[2].Text == "first", "history oldest last");
            history.Add("fourth");
            Check(history.Items.Count == 3, "history limit trims");
            Check(history.Items[0].Text == "fourth", "history newest after trim");
            Check(history.Items[2].Text == "second", "history oldest evicted");
            history.Limit = 2;
            Check(history.Items.Count == 2, "history limit setter trims");
            Check(history.Items[0].Text == "fourth", "history limit setter newest");
            Check(history.Limit == 2, "history limit getter");

            string persistPath = Path.Combine(baseDir, "history2.dat");
            TranscriptHistory a = new TranscriptHistory(persistPath, 10);
            a.Add("hello persist");
            a.Add("second persist");
            Check(File.Exists(persistPath), "history file persisted");
            byte[] raw = File.ReadAllBytes(persistPath);
            string decoded = Encoding.UTF8.GetString(raw);
            Check(decoded.IndexOf("hello persist") < 0, "history file encrypted");
            TranscriptHistory b = new TranscriptHistory(persistPath, 10);
            Check(b.Items.Count == 2, "history persist count");
            Check(b.Items[0].Text == "second persist", "history persist newest");
            Check(b.Items[1].Text == "hello persist", "history persist oldest");

            a.Clear();
            Check(a.Items.Count == 0, "history clear count");
            Check(!File.Exists(persistPath), "history clear deletes file");
            TranscriptHistory c = new TranscriptHistory(persistPath, 10);
            Check(c.Items.Count == 0, "history clear persists");

            File.WriteAllBytes(persistPath, new byte[] { 1, 2, 3, 4, 5 });
            TranscriptHistory d = new TranscriptHistory(persistPath, 10);
            Check(d.Items.Count == 0, "history corrupt empty");
            d.Add("after corrupt");
            Check(d.Items.Count == 1, "history add after corrupt");
            Check(d.Items[0].Text == "after corrupt", "history text after corrupt");
        }

        private static void TestLog(string baseDir)
        {
            string logPath = Path.Combine(baseDir, "app.log");
            AppLog log = new AppLog(logPath);
            log.Info("hello log");
            Check(File.Exists(logPath), "log file created");
            string content = File.ReadAllText(logPath, new UTF8Encoding(false));
            Check(content.IndexOf("INFO") >= 0, "log info level");
            Check(content.IndexOf("hello log") >= 0, "log info message");

            log.Info("line1\nline2\rline3");
            string content2 = File.ReadAllText(logPath, new UTF8Encoding(false));
            Check(content2.IndexOf("line1 line2 line3") >= 0, "log single line");

            log.Error("oops", new InvalidOperationException("bad thing"));
            string content3 = File.ReadAllText(logPath, new UTF8Encoding(false));
            Check(content3.IndexOf("ERROR") >= 0, "log error level");
            Check(content3.IndexOf("oops") >= 0, "log error message");
            Check(content3.IndexOf("bad thing") >= 0, "log error detail");

            string rollPath = Path.Combine(baseDir, "roll.log");
            string rollOld = Path.Combine(baseDir, "roll.old.log");
            string filler = new string('a', 600 * 1024);
            File.WriteAllText(rollPath, filler, new UTF8Encoding(false));
            AppLog rollLog = new AppLog(rollPath);
            rollLog.Info("rolled message");
            Check(File.Exists(rollOld), "log roll creates old log");
            Check(File.Exists(rollPath), "log roll new log exists");
            string newContent = File.ReadAllText(rollPath, new UTF8Encoding(false));
            Check(newContent.IndexOf("rolled message") >= 0, "log rolled message");
            Check(newContent.IndexOf("INFO") >= 0, "log rolled level");
        }

        private static void TestDescribeLabel()
        {
            uint modifiers;
            uint key;
            GlobalHotkeys.Describe(HotkeyChoice.CtrlSpace, out modifiers, out key);
            Check(modifiers == 0x0002 && key == 0x20, "describe ctrlspace");
            GlobalHotkeys.Describe(HotkeyChoice.CtrlShiftSpace, out modifiers, out key);
            Check(modifiers == (0x0002 | 0x0004) && key == 0x20, "describe ctrlshiftspace");
            GlobalHotkeys.Describe(HotkeyChoice.CtrlAltSpace, out modifiers, out key);
            Check(modifiers == (0x0002 | 0x0001) && key == 0x20, "describe ctrlaltspace");
            GlobalHotkeys.Describe(HotkeyChoice.AltShiftSpace, out modifiers, out key);
            Check(modifiers == (0x0001 | 0x0004) && key == 0x20, "describe altshiftspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.CtrlSpace) == "Ctrl+Space", "label ctrlspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.CtrlShiftSpace) == "Ctrl+Shift+Space", "label ctrlshiftspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.CtrlAltSpace) == "Ctrl+Alt+Space", "label ctrlaltspace");
            Check(GlobalHotkeys.Label(HotkeyChoice.AltShiftSpace) == "Alt+Shift+Space", "label altshiftspace");
        }

        private static void TestCommandFor()
        {
            string command = Autostart.CommandFor("C:\\Tools\\Murmur.exe");
            Check(command == "\"C:\\Tools\\Murmur.exe\" --background", "autostart command quotes path and launches quietly");
            string empty = Autostart.CommandFor("");
            Check(empty == "\"\"", "commandfor empty");
        }

        private static void TestInputSize()
        {
            if (IntPtr.Size == 8)
            {
                Check(AutoPaste.InputSize == 40, "autopaste input size 40 on x64");
            }
            else
            {
                Check(AutoPaste.InputSize >= 28, "autopaste input size sane on x86");
            }
            System.Reflection.MethodInfo trySend = typeof(AutoPaste).GetMethod("TrySendCtrlV");
            Check(trySend != null, "autopaste trysend exists");
            Check(trySend.ReturnType == typeof(bool), "autopaste trysend returns bool");
            System.Reflection.ParameterInfo[] pars = trySend.GetParameters();
            Check(pars.Length == 1, "autopaste trysend one param");
            System.Reflection.MethodInfo send = typeof(AutoPaste).GetMethod("SendCtrlV");
            Check(send != null, "autopaste sendctrlv kept");
            Check(send.ReturnType == typeof(void), "autopaste sendctrlv void");
        }

        private static void TestAutoPasteGuard()
        {
            IntPtr window = new IntPtr(4242);
            AutoPasteTarget target = new AutoPasteTarget(window, 7);
            Check(target.IsCaptured, "autopaste captured target");
            Check(!new AutoPasteTarget(IntPtr.Zero, 7).IsCaptured, "autopaste zero hwnd not captured");

            string error;
            Check(AutoPaste.ValidateTarget(target, window, 7, false, out error), "autopaste valid snapshot accepted");
            Check(error == null, "autopaste valid snapshot no error");

            Check(!AutoPaste.ValidateTarget(new AutoPasteTarget(IntPtr.Zero, 7), IntPtr.Zero, 7, false, out error), "autopaste zero hwnd rejected");
            Check(error != null, "autopaste zero hwnd error");
            Check(!AutoPaste.ValidateTarget(target, new IntPtr(99), 7, false, out error), "autopaste changed window rejected");
            Check(error != null, "autopaste changed window error");
            Check(!AutoPaste.ValidateTarget(target, window, 8, false, out error), "autopaste changed clipboard rejected");
            Check(error != null, "autopaste changed clipboard error");
            Check(!AutoPaste.ValidateTarget(target, window, 7, true, out error), "autopaste held modifier rejected");
            Check(error != null, "autopaste held modifier error");

            bool injected;
            Check(RunGuardedAutoPaste(target, window, 7, false, out injected, out error), "autopaste guard delegate accepts valid snapshot");
            Check(injected, "autopaste guard delegate injects once");
            Check(error == null, "autopaste guard delegate valid no error");

            Check(!RunGuardedAutoPaste(new AutoPasteTarget(IntPtr.Zero, 7), IntPtr.Zero, 7, false, out injected, out error), "autopaste guard delegate zero hwnd");
            Check(!injected, "autopaste guard delegate zero hwnd no inject");
            Check(!RunGuardedAutoPaste(target, new IntPtr(99), 7, false, out injected, out error), "autopaste guard delegate changed window");
            Check(!injected, "autopaste guard delegate changed window no inject");
            Check(!RunGuardedAutoPaste(target, window, 8, false, out injected, out error), "autopaste guard delegate changed clipboard");
            Check(!injected, "autopaste guard delegate changed clipboard no inject");
            Check(!RunGuardedAutoPaste(target, window, 7, true, out injected, out error), "autopaste guard delegate held modifier");
            Check(!injected, "autopaste guard delegate held modifier no inject");

            bool injectorCalled = false;
            bool sent = AutoPaste.TrySendToTarget(
                target,
                delegate { return window; },
                delegate { return 7u; },
                delegate { return false; },
                delegate(out string injectError)
                {
                    injectorCalled = true;
                    injectError = "inject failed";
                    return false;
                },
                out error);
            Check(!sent, "autopaste injector failure returns false");
            Check(injectorCalled, "autopaste injector failure reached injector");
            Check(error == "inject failed", "autopaste injector failure error kept");

            injectorCalled = false;
            sent = AutoPaste.TrySendToTarget(
                target,
                ThrowForeground,
                delegate { return 7u; },
                delegate { return false; },
                delegate(out string injectError)
                {
                    injectorCalled = true;
                    injectError = null;
                    return true;
                },
                out error);
            Check(!sent, "autopaste provider failure returns false");
            Check(!injectorCalled, "autopaste provider failure no inject");
            Check(error != null, "autopaste provider failure error");

            Check(!AutoPaste.TrySendToTarget(target, null, null, null, null, out error), "autopaste guard null providers rejected");
            Check(error != null, "autopaste guard null providers error");

            System.Reflection.MethodInfo capture = typeof(AutoPaste).GetMethod("CaptureTarget");
            Check(capture != null, "autopaste capture target exists");
            Check(capture.ReturnType == typeof(AutoPasteTarget), "autopaste capture target returns target");
            Check(capture.GetParameters().Length == 0, "autopaste capture target takes no args");
            System.Reflection.MethodInfo guarded = typeof(AutoPaste).GetMethod(
                "TrySendToTarget",
                new Type[] { typeof(AutoPasteTarget), typeof(string).MakeByRefType() });
            Check(guarded != null, "autopaste guarded send exists");
            Check(guarded.ReturnType == typeof(bool), "autopaste guarded send returns bool");
        }

        private static void TestAutoPasteDelivery()
        {
            IntPtr original = new IntPtr(10), current = new IntPtr(20);
            AutoPasteTarget snapshot = new AutoPasteTarget(current, 77);
            AutoPasteTarget selected = AutoPaste.SelectTarget(PasteDestination.CurrentWindow, original, snapshot);
            Check(selected.WindowHandle == current && selected.ClipboardSequence == 77, "completion focus accepts switching windows during dictation");
            selected = AutoPaste.SelectTarget(PasteDestination.OriginalWindow, original, snapshot);
            Check(selected.WindowHandle == original && selected.ClipboardSequence == 77, "original window policy retains original target and new clipboard");

            AutoPasteDelivery delivery = new AutoPasteDelivery();
            int sends = 0;
            bool held = true;
            AutoPaste.Injector guarded = delegate(out string message) {
                return AutoPaste.TrySendToTarget(snapshot, delegate { return current; }, delegate { return 77u; }, delegate { return held; },
                    delegate(out string failure) { sends++; failure = null; return true; }, out message);
            };
            string error;
            Check(delivery.Attempt(0, guarded, out error) == PasteProgress.WaitingForKeys && sends == 0, "held Ctrl waits instead of dropping paste");
            held = false;
            Check(delivery.Attempt(25, guarded, out error) == PasteProgress.Sent && sends == 1, "paste sends as soon as modifier released");
            Check(delivery.Attempt(50, guarded, out error) == PasteProgress.Skipped && sends == 1, "completed paste never sends twice");

            delivery = new AutoPasteDelivery();
            held = true;
            Check(delivery.Attempt(1000, guarded, out error) == PasteProgress.Skipped && sends == 1, "held-key retry is bounded");
            held = false;
            Check(delivery.Attempt(1025, guarded, out error) == PasteProgress.Skipped && sends == 1, "expired paste cannot fire later");

            delivery = new AutoPasteDelivery();
            Check(delivery.Attempt(1500, guarded, out error) == PasteProgress.Skipped && sends == 1, "late UI timer cannot paste after deadline even when keys are released");

            delivery = new AutoPasteDelivery();
            current = new IntPtr(30);
            Check(delivery.Attempt(0, guarded, out error) == PasteProgress.Skipped && sends == 1, "changed focus cancels even inside retry period");
            current = snapshot.WindowHandle;
            Check(delivery.Attempt(25, guarded, out error) == PasteProgress.Skipped && sends == 1, "returning focus never resurrects cancelled paste");
        }

        private static bool RunGuardedAutoPaste(
            AutoPasteTarget target,
            IntPtr foregroundWindow,
            uint clipboardSequence,
            bool modifierKeyHeld,
            out bool injected,
            out string error)
        {
            bool called = false;
            bool sent = AutoPaste.TrySendToTarget(
                target,
                delegate { return foregroundWindow; },
                delegate { return clipboardSequence; },
                delegate { return modifierKeyHeld; },
                delegate(out string injectError)
                {
                    called = true;
                    injectError = null;
                    return true;
                },
                out error);
            injected = called;
            return sent;
        }

        private static IntPtr ThrowForeground()
        {
            throw new InvalidOperationException("foreground lookup failed");
        }

        private static void TestDeleteFile(string baseDir)
        {
            string path = Path.Combine(baseDir, "todelete.dat");
            File.WriteAllText(path, "junk", new UTF8Encoding(false));
            Check(File.Exists(path), "deletefile setup exists");
            TranscriptHistory.DeleteFile(path);
            Check(!File.Exists(path), "deletefile deletes");
            bool threw = false;
            try
            {
                TranscriptHistory.DeleteFile(path);
            }
            catch
            {
                threw = true;
            }
            Check(!threw, "deletefile missing no throw");
            threw = false;
            try
            {
                TranscriptHistory.DeleteFile(null);
                TranscriptHistory.DeleteFile("");
            }
            catch
            {
                threw = true;
            }
            Check(!threw, "deletefile null empty no throw");
            string nested = Path.Combine(baseDir, "nested-delete.dat");
            File.WriteAllText(nested, "data", new UTF8Encoding(false));
            TranscriptHistory.DeleteFile(nested);
            Check(!File.Exists(nested), "deletefile nested deletes");
            TranscriptHistory history = new TranscriptHistory(nested, 5);
            history.Add("still works after deletefile");
            Check(history.Items.Count == 1, "deletefile history usable");
            Check(history.Items[0].Text == "still works after deletefile", "deletefile history text");
        }

        private static void TestHotkeyBothIds()
        {
            GlobalHotkeys hotkeys = new GlobalHotkeys();
            try
            {
                pressedCount = 0;
                cancelCount = 0;
                hotkeys.Pressed += OnTestPressed;
                hotkeys.CancelPressed += OnTestCancel;
                SendHotkey(hotkeys, 1);
                Check(pressedCount == 1, "hotkey id 1 raises pressed");
                SendHotkey(hotkeys, 3);
                Check(pressedCount == 2, "hotkey id 3 raises pressed");
                Check(cancelCount == 0, "hotkey main ids do not raise cancel");
                SendHotkey(hotkeys, 2);
                Check(cancelCount == 1, "hotkey cancel id raises cancel");
                Check(pressedCount == 2, "hotkey cancel does not raise pressed");
            }
            finally
            {
                hotkeys.Dispose();
            }
            Check(!hotkeys.SetCancelActive(true), "disposed hotkey owner reports cancel registration failure");
        }

        private static void OnTestPressed()
        {
            pressedCount++;
        }

        private static void OnTestCancel()
        {
            cancelCount++;
        }

        private static void SendHotkey(GlobalHotkeys hotkeys, int id)
        {
            System.Reflection.MethodInfo method = typeof(GlobalHotkeys).GetMethod("WndProc", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Check(method != null, "hotkey wndproc exists");
            Message m = new Message();
            m.Msg = 0x0312;
            m.WParam = new IntPtr(id);
            m.LParam = IntPtr.Zero;
            m.HWnd = IntPtr.Zero;
            object[] args = new object[1];
            args[0] = m;
            try
            {
                method.Invoke(hotkeys, args);
            }
            catch (System.Reflection.TargetInvocationException)
            {
            }
        }
    }
}
