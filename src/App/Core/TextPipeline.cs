using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Murmur.App.Core
{
    public sealed class ReplacementRule
    {
        public string From;
        public string To;
        public bool Enabled = true;
    }

    public sealed class VocabularyRule
    {
        public string Term;
        public string[] SoundsLike;
        public bool Enabled = true;
    }

    public sealed class SnippetRule
    {
        public string Trigger;
        public string Text;
        public bool Enabled = true;
    }

    public sealed class TextRules
    {
        internal const int MaxEntries = 2000;
        internal const int MaxAliases = 16;
        internal const int MaxPhraseLength = 200;
        internal const int MaxSnippetLength = 4000;
        private const int MaxFileBytes = 16 * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly string[] Help = {
            "Rules are applied to completed dictation. Enabled defaults to true. Add entries to the matching list.",
            "Replacements example: {\"From\":\"murmur app\",\"To\":\"Murmur\",\"Enabled\":true}",
            "Vocabulary example: {\"Term\":\"PyTorch\",\"SoundsLike\":[\"pie torch\"],\"Enabled\":true}",
            "Snippets example: {\"Trigger\":\"my signature\",\"Text\":\"Thanks,\\nAlex\",\"Enabled\":true}"
        };

        public bool Verbatim;
        public bool RemoveFillers = true;
        public bool FixSelfCorrections = true;
        public bool FuzzyVocabulary = true;
        public bool FormatTechnicalText = true;
        public List<ReplacementRule> Replacements = new List<ReplacementRule>();
        public List<VocabularyRule> Vocabulary = new List<VocabularyRule>();
        public List<SnippetRule> Snippets = new List<SnippetRule>();

        public static TextRules Load(string path, AppLog log = null)
        {
            TextRules rules;
            TryLoad(path, log, out rules);
            return rules;
        }

        internal static bool TryLoad(string path, AppLog log, out TextRules rules)
        {
            rules = new TextRules();
            try
            {
                using (FileStream file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (StreamReader reader = new StreamReader(file, Utf8))
                {
                    if (file.Length > MaxFileBytes) throw new InvalidDataException();
                    TextRules loaded = CreateSerializer().Deserialize<TextRules>(reader.ReadToEnd());
                    if (loaded == null) throw new InvalidDataException();
                    rules = loaded.Bounded();
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (Exception error)
            {
                if (log != null) log.Error("Could not read word rules (" + error.GetType().Name + ").", null);
                return false;
            }
            return true;
        }

        public void Save(string path)
        {
            TextRules rules = Bounded();
            JavaScriptSerializer serializer = CreateSerializer();
            StringBuilder json = new StringBuilder();
            json.AppendLine("{");
            json.Append("  \"_help\": ").Append(serializer.Serialize(Help)).AppendLine(",");
            json.Append("  \"Verbatim\": ").Append(serializer.Serialize(rules.Verbatim)).AppendLine(",");
            json.Append("  \"RemoveFillers\": ").Append(serializer.Serialize(rules.RemoveFillers)).AppendLine(",");
            json.Append("  \"FixSelfCorrections\": ").Append(serializer.Serialize(rules.FixSelfCorrections)).AppendLine(",");
            json.Append("  \"FuzzyVocabulary\": ").Append(serializer.Serialize(rules.FuzzyVocabulary)).AppendLine(",");
            json.Append("  \"FormatTechnicalText\": ").Append(serializer.Serialize(rules.FormatTechnicalText)).AppendLine(",");
            AppendList(json, serializer, "Replacements", rules.Replacements).AppendLine(",");
            AppendList(json, serializer, "Vocabulary", rules.Vocabulary).AppendLine(",");
            AppendList(json, serializer, "Snippets", rules.Snippets).AppendLine();
            json.AppendLine("}");
            string contents = json.ToString();
            if (Utf8.GetByteCount(contents) > MaxFileBytes) throw new InvalidDataException("Word rules are too large.");

            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, contents, Utf8);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                try { File.Delete(temp); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        private static JavaScriptSerializer CreateSerializer()
        {
            return new JavaScriptSerializer { MaxJsonLength = MaxFileBytes, RecursionLimit = 16 };
        }

        private static StringBuilder AppendList<T>(StringBuilder json, JavaScriptSerializer serializer, string name, List<T> entries)
        {
            json.Append("  \"").Append(name).Append("\": [");
            for (int i = 0; i < entries.Count; i++)
            {
                if (i == 0) json.AppendLine();
                else json.AppendLine(",");
                json.Append("    ").Append(serializer.Serialize(entries[i]));
            }
            if (entries.Count > 0) json.AppendLine().Append("  ");
            return json.Append("]");
        }

        internal TextRules Bounded()
        {
            TextRules rules = new TextRules {
                Verbatim = Verbatim, RemoveFillers = RemoveFillers,
                FixSelfCorrections = FixSelfCorrections, FuzzyVocabulary = FuzzyVocabulary,
                FormatTechnicalText = FormatTechnicalText
            };
            if (Replacements != null)
                rules.Replacements.AddRange(Replacements.Take(MaxEntries).Where(rule =>
                    rule != null && IsPhrase(rule.From) && rule.To != null && rule.To.Length <= MaxSnippetLength));
            if (Vocabulary != null)
            {
                foreach (VocabularyRule rule in Vocabulary.Take(MaxEntries))
                {
                    if (rule == null || !IsPhrase(rule.Term)) continue;
                    rules.Vocabulary.Add(new VocabularyRule {
                        Term = rule.Term, Enabled = rule.Enabled,
                        SoundsLike = rule.SoundsLike == null ? new string[0] : rule.SoundsLike.Take(MaxAliases).Where(IsPhrase).ToArray()
                    });
                }
            }
            if (Snippets != null)
                rules.Snippets.AddRange(Snippets.Take(MaxEntries).Where(rule =>
                    rule != null && IsPhrase(rule.Trigger) && rule.Text != null && rule.Text.Length <= MaxSnippetLength));
            return rules;
        }

        private static bool IsPhrase(string value)
        {
            return value != null && value.Length <= MaxPhraseLength && !string.IsNullOrWhiteSpace(value);
        }
    }

    // A snapshot of the rules. Apply uses only local state, including for fuzzy matching.
    public sealed class TextPipeline
    {
        private const RegexOptions WordOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private const int MaxFuzzyReplacements = 3;
        private const string SpeechWord = @"\p{L}[\p{L}\p{M}]*(?:['’][\p{L}\p{M}]+)*";
        private const string Months = "january|february|march|april|may|june|july|august|september|october|november|december";
        private const string Weekdays = "monday|tuesday|wednesday|thursday|friday|saturday|sunday";
        private const string DayOfMonth = @"\d{1,2}(?:st|nd|rd|th)?";
        private const string NumberWords = "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen " +
            "sixteen seventeen eighteen nineteen twenty thirty forty fifty sixty seventy eighty ninety hundred thousand million billion trillion";
        private const string NumericToken = @"(?<![\w+-])[+-]?\p{Nd}+";
        private static readonly string NumberWord = "(?:" + NumberWords.Replace(' ', '|') + @")(?![\w'’])";
        private static readonly string NumberPhrase = NumberWord +
            @"(?:(?:[ \t-]+|(?<=hundred|thousand|million|billion|trillion)[ \t]+and[ \t]+)" + NumberWord + @"){0,5}";
        private static readonly string CorrectionItem = @"(?:[+-]?\p{Nd}+|" + NumberPhrase + "|" + SpeechWord + ")";
        private const string TimeSuffix = @"[ \t]*(?i:[ap](?:\.?m)\b\.?)";
        private const string PathTail = @"[^\s<>""'`“”‘’]";
        private const string RepeatSeparator = @"(?:[ \t]+|[ \t]*,[ \t]*)";
        private const string TechnicalTld = "com|org|net|io|dev|ai|co|uk|edu|gov";
        private const string DomainLabel = @"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?";
        private const string TechnicalStart = @"(?<![\w@./\\:+-])";
        private const string TechnicalEnd = @"(?![\w@/\\:#%'-]|’|\.[\w.-]|,\d|\?\S)";
        private static readonly Regex Fillers = new Regex(@"(?<![\w'’-])(?:um|uh|erm|er|ah|uhm|hmm|mm)(?![\w'’-]),?[ \t]*", WordOptions);
        private static readonly Regex Stutters = new Regex(
            @"(?<![\w'’-])(?<word>" + SpeechWord + @")(?<second>" + RepeatSeparator + @"\k<word>(?![\w'’-]))" +
            @"(?:" + RepeatSeparator + @"\k<word>(?![\w'’-]))*", WordOptions);
        private static readonly Regex PhraseRepeats = new Regex(
            @"(?<![\w'’-])(?<phrase>(?<first>" + SpeechWord + @")[ \t]+(?<second>" + SpeechWord + @")" +
            @"(?:[ \t]+(?<third>" + SpeechWord + @"))?)(?:" + RepeatSeparator +
            @"\k<first>[ \t]+\k<second>(?(third)[ \t]+\k<third>)(?![\w'’-]))+", WordOptions);
        private static readonly Regex HyphenStutters = new Regex(
            @"(?<![\w'’-])(?<fragment>[\p{L}\p{M}]+)-[ \t]+(?=\k<fragment>)", WordOptions);
        private static readonly Regex Corrections = new Regex(
            @"(?<![\w'’+/-])(?<before>" + CorrectionItem + @")[ \t]*" +
            @"(?:,[ \t]*(?<shortReply>no[ \t]+wait[ \t]*,[ \t]*actually)(?:[ \t]*,[ \t]*|[ \t]+)" +
            @"|(?<shortReply>[.!])[ \t]+(?:no|sorry|i[ \t]+mean)[ \t]*,[ \t]*" +
            @"|,[ \t]*(?:no(?:[ \t]+wait)?|sorry|i[ \t]+mean|actually)[ \t]*,[ \t]*(?![ \t]|actually(?![\w'’])))" +
            @"(?=(?<after>" + CorrectionItem + @")(?![\w'’+/-])(?(shortReply)[ \t]*(?=[.!?](?!\w)|\r?\n|\z)))", WordOptions);
        private static readonly Regex ProtectedText = new Regex(
            @"(?<quoted>(?<!`)(?<ticks>`+)(?!`)[\s\S]*?(?<!`)\k<ticks>(?!`)" +
            @"|""(?:\\[^\r\n]|[^""\\])*""|“[^”]*”|‘(?:’(?=\w)|[^’])*’(?!\w)" +
            @"|(?<!\w)'(?:\\[^\r\n]|'(?=\w)|[^'\\\r\n])*'(?!\w))" +
            @"|(?<![\w@])[\w.!#$%&'*+/=?^_{}`|~\-]+@[\w\-]+(?:\.[\w\-]+)+(?![\w@])" +
            @"|(?<!\w)(?i:[a-z][a-z0-9+.\-]*://|www\.)" + PathTail + "+" +
            @"|(?<!\w)(?:[a-zA-Z]:[/\\]|(?:\.\.?|~)?/|\\\\|[\w.\-]+[/\\])" + PathTail + "*" +
            @"|(?<![\w@.-])(?i:(?:[a-z0-9-]+\.)+(?:com|org|net|edu|gov|io|dev|app|ai|me|co|uk|us|ca|au|de))(?![\w-]|\.[\w-])" +
            @"(?:/" + PathTail + "*|[?:#]" + PathTail + "+)?" +
            @"|(?<![\w@.-])(?=[\w.-]*\p{L})(?:\.[\w-]+|[\w-]+\.[\w-]+)(?:\.[\w-]+)*(?![\w-]|\.[\w-])" +
            @"|(?<![\w@.-])(?i:localhost):[0-9]+(?!\w)" +
            @"|(?<![\w-])--[\w-]+(?:=" + PathTail + "+)?" +
            @"|(?<!\w)(?=[\w]*[\p{L}\p{Nd}])\w*_\w*(?!\w)" +
            @"|(?<!\w)(?=\w*\p{Ll})\p{L}[\p{L}\p{M}\p{Nd}]*\p{Lu}[\p{L}\p{M}\p{Nd}]*(?!\w)" +
            @"|(?<!\w)(?i:[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12})(?!\w)" +
            @"|(?<!\w)(?i:(?:0x[0-9a-f]+|(?=[0-9a-f]*[0-9])(?=[0-9a-f]*[a-f])[0-9a-f]{7,}))(?!\w)" +
            @"|(?<!\w)(?i:(?:(?:" + Weekdays + @"),?[ \t]+)?(?:(?:" + Months + @")[ \t]+" + DayOfMonth +
                @"(?:,?[ \t]+\d{4})?|" + DayOfMonth + @"[ \t]+(?:" + Months + @"))|(?:" + Weekdays + @")[ \t]+" + DayOfMonth + @")(?!\w)" +
            @"|(?<!\w)\d{4}-\d{2}-\d{2}[Tt]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:[Zz]|[+-]\d{2}:?\d{2})?(?!\w)" +
            "|" + NumericToken + @"(?:[.,:/-]\p{Nd}+)+(?:" + TimeSuffix + @"|%)?(?!\w)" +
            "|" + NumericToken + "(?:" + TimeSuffix + "|%)" +
            "|(?<integer>" + NumericToken + @")(?!\w)", RegexOptions.CultureInvariant);
        private static readonly Regex Spaces = new Regex(@"[ \t]+");
        private static readonly Regex TechnicalText = new Regex(
            TechnicalStart + @"(?:(?<host>(?i:localhost))[ \t]+(?<port>[0-9]+)" +
            @"|(?<=\A|[.!?][ \t]+|\n[ \t]*|\b(?i:to|email|mail|at)[ \t]+)" +
            @"(?<name>[a-z0-9_-]+(?:\.[a-z0-9_-]+)*)[ \t]+(?i:at)[ \t]+(?<domain>(?i:(?:" + DomainLabel + @"\.)+(?:" + TechnicalTld + @")))" +
            @"|(?<label>" + DomainLabel + @")[ \t]+(?i:dot)[ \t]+(?<tld>(?i:" + TechnicalTld + @")))" + TechnicalEnd,
            RegexOptions.CultureInvariant);
        private static readonly Regex AsciiWords = new Regex(@"[A-Za-z]+");
        private static readonly Regex AsciiPhrase = new Regex(@"\A[A-Za-z]+(?:[ \t]+[A-Za-z]+)*\z");
        private static readonly HashSet<string> LegitimateDoubles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "that", "had", "is" };
        private static readonly HashSet<string> WeekdayNames = new HashSet<string>(Weekdays.Split('|'), StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> MonthNames = new HashSet<string>(Months.Split('|'), StringComparer.OrdinalIgnoreCase);
        private static readonly Regex SpokenNumber = new Regex(@"\A" + NumberPhrase + @"\z", WordOptions);
        // The 2,500 most frequent ASCII words in google-10000-english.
        // https://github.com/first20hours/google-10000-english (derived from the Google Web Trillion Word Corpus).
        private static readonly HashSet<string> CommonWords = new HashSet<string>((
            "a ability able about above abstract abuse ac academic accept acceptance accepted access accessories accommodation " +
            "according account accounting accounts across act action actions active activities activity actual actually ad add " +
            "added addition additional address admin administration administrative ads adult adults advance advanced advantage " +
            "adventure advertise advertisement advertising advice affairs affiliate affiliates africa african after again against " +
            "age agencies agency agent agents ago agree agreement aid aids air airport al album alert all allow allowed allows " +
            "almost alone along already also alternative although always am amateur amazon america american among amount an anal " +
            "analysis and angeles animal animals announcements annual anonymous another answer answers anti any anyone anything " +
            "apartments apparel appear appears apple applicable application applications applied apply approach appropriate " +
            "approval approved approximately apr april ar architecture archive archives are area areas argument arizona army " +
            "around art article articles artist artists arts as asia asian ask asked ass assembly assessment assistance assistant " +
            "associate associated associates association at atlanta atom attack attention attorney au auction auctions audio aug " +
            "august australia australian author authority authors auto automatically automotive availability available ave avenue " +
            "average avoid award awards away az b baby back background bad bag balance ball band bank bar base baseball based " +
            "basic basis basket basketball battery bay be beach bear beautiful beauty became because become bed been before began " +
            "begin beginning behavior behind being believe below benefit benefits best better between beyond bible bid big bill " +
            "bin binding birth bit black block blog blogs blood blue board boards boat bob body bondage book books born boston " +
            "both bottom box boy boys brain branch brand brands break breakfast breast bridge brief bring british brother brought " +
            "brown browse browser budget bug build building built bus bush business businesses but button buy buyer buying by c " +
            "ca cable calendar california call called calls came camera cameras camp campaign campus can canada canadian cancer " +
            "canon capacity capital car card cards care career careers carolina carry cars cart case cases cash casino cast cat " +
            "catalog categories category cause cc cd cds cell cells center centers central centre century certain certificate " +
            "certified chain chair challenge chance change changed changes changing channel chapter character characters charge " +
            "charges charles chart chat cheap check chemical chicago chief child children china chinese choice choose chris " +
            "christian christmas church cities city civil claim claims class classes classic classical classifieds clean clear " +
            "clearly click client clients clinical clips close closed clothing club clubs cm cnet co coast cock code codes coffee " +
            "cold collection college color colorado columbia column com come comes coming command comment comments commerce " +
            "commercial commission committee common communication communications communities community companies company compare " +
            "compared comparison competition complete completed completely complex compliance component components comprehensive " +
            "computer computers computing condition conditions conference configuration congress connect connection consider " +
            "considered construction consumer contact contacts contains content contents context continue continued contract " +
            "control cool copy copyright core corner corporate corporation correct cost costs could council count counter " +
            "countries country county couple course courses court cover coverage covered covers create created creating creative " +
            "credit credits creek crime criminal criteria critical cross ct cultural culture cum cup currency current currently " +
            "custom customer customers cut cvs d da daily dakota damage dance dark data database date dates dating dave david day " +
            "days dc de dead deal deals death debt dec december decided decision dedicated deep default defense define defined " +
            "definition degree del delete delivery demand department depth des described description design designated designed " +
            "designs desk desktop detail detailed details determine determined dev develop developed developer developing " +
            "development device devices di diamond dictionary did die died diego diet difference different difficult digital " +
            "dining direct direction directions directly director directory disc disclaimer discount discuss discussion " +
            "discussions disease disk display distance distribution district division dj do doctor document documentation " +
            "documents does dog doing dollar dollars domain domestic done door double down download downloads dr draft dream " +
            "drive driver driving drop drug drugs du due during duty dvd dvds e each earlier early earth easily east eastern easy " +
            "ebay economic economy ed edge edit edition editor education educational effect effective effects effort efforts eg " +
            "eight either el election electric electrical electronic electronics element elements else em email emergency " +
            "employee employees employment en enable end ended ending ends energy engine engineering england english enjoy " +
            "enlarge enough ensure enter enterprise entertainment entire entries entry environment environmental equal equipment " +
            "error errors especially essential est established estate estimated et etc eu eur europe european evaluation even " +
            "evening event events ever every everyone everything evidence ex example examples excellent except exchange executive " +
            "exercise existing expect expected experience expert experts express extended extension external extra eye eyes f " +
            "face facilities facility fact factor factors facts faculty failure fair faith fall falls false families family fan " +
            "fantasy faq far farm fashion fast fat father favorite fax feature featured features feb february federal fee feed " +
            "feedback feel fees feet felt female festival few fi fiction field fields figure file files fill film films filter " +
            "final finally finance financial find finding fine fire firm first fish fishing fit fitness five fix fixed fl flag " +
            "flash flat flight flights floor florida flow flower flowers focus follow following follows food foot football for " +
            "force forces ford foreign forest form format former forms fort forum forums forward found foundation four frame " +
            "framework france francisco free freedom french frequently fresh fri friday friend friendly friends from front ft " +
            "fuck fucking fuel full fully fun function functional functions fund funding funds funny furniture further future g " +
            "ga gain galleries gallery game games gamma garden gas gave gay gear gene general generally generated generation " +
            "george georgia german germany get gets getting gift gifts girl girls give given gives giving glass global gmt go " +
            "goal goals god goes going gold golden golf gone good goods google got government grade graduate grand grant graphic " +
            "graphics great greater green ground group groups growing growth guarantee guest guide guidelines guides guitar guy " +
            "guys h had hair half hall hand handle hands happy hard hardcore hardware harry has have having hawaii he head " +
            "headlines health hear heard hearing heart heat heavy held hello help helpful hentai her here hi high higher highest " +
            "highly hill him himself hire his historical history hit hits hold holiday holidays home homepage homes hong hope " +
            "horse hospital host hosting hot hotel hotels hour hours house housing houston how however hp hr html huge human i " +
            "ibm ice icon id idea ideas identified identify ie if ii iii il illinois im image images immediately impact " +
            "implementation important improve improvement in inc incest inch include included includes including income increase " +
            "increased independent index india indian indiana individual individuals industrial industry info information " +
            "informed initial inn input inside install installation installed instead institute institutions instructions " +
            "instruments insurance int integrated integration intended interactive interest interested interesting interests " +
            "interface internal international internet interview into introduction investment involved iowa ip ipod iraq ireland " +
            "iron is isbn island islands israel issue issued issues it italian italy item items its itself iv j jack jackson " +
            "james jan january japan japanese java jersey jesus jewelry jim job jobs joe john johnson join joined joint jones " +
            "journal jul july jump jun june just justice k kansas kb keep key keyword keywords kids kind kinds king kingdom kit " +
            "kitchen km know knowledge known kong l la lab label labor laboratory lack lake land language languages large larger " +
            "largest las laser last late later latest latin law laws lcd le lead leader leaders leadership leading league learn " +
            "learning least leather leave led lee left legal length lesbian less let letter letters level levels library license " +
            "life light lighting like likely limit limited line lines link links linux list listed listen listing listings lists " +
            "literature little live lives living llc load loan loans local located location locations log login logo london long " +
            "longer look looked looking looks lord los loss lost lot lots louis love low lower lowest ltd lyrics m ma mac machine " +
            "machines made magazine magazines magic mail mailing main maintain maintenance major make makes making male man " +
            "manage management manager manual manufacturer manufacturers manufacturing many map maps mar march marine mark market " +
            "marketing markets martin mary mass massachusetts master match matching material materials matter mature max maximum " +
            "may maybe mb md me mean means measure measures media medical medicine medium meet meeting meetings member members " +
            "membership memory men mental menu merchant message messages met metal method methods mexico mi michael michigan " +
            "microsoft mid middle might mike miles milf military million min mind mini minimum minister minnesota minute minutes " +
            "miscellaneous miss missing mission mix mm mo mobile mode model models modern modified module moment mon monday money " +
            "monitor monitoring month monthly months more morning mortgage most mother motion motor motorola mount mountain mouse " +
            "move moved movement movie movies moving mr ms msn much multi multimedia multiple museum music musical must my myself " +
            "n na naked name named names nation national native natural nature navigation nc ne near necessary need needed needs " +
            "net network networking networks never new news newsletter newsletters next nice night nj no nokia non none nor " +
            "normal north northern not note notes nothing notice nov november now nuclear nude number numbers nursing ny o object " +
            "objects obtained ocean oct october of off offer offered offering offers office officer official often oh ohio oil ok " +
            "old older on once one ones online only ontario open opening operating operation operations opinion opinions " +
            "opportunities opportunity option optional options or oral orange order orders oregon organization organizations " +
            "original os other others otherwise our out outdoor output outside over overall overview own owned owner owners p pa " +
            "pacific pack package packages page pages paid pain palm panel paper paperback papers parent parents paris park " +
            "parking part particular particularly parties partner partners parts party pass passed password past patch path " +
            "patient patients pattern paul pay payment payments paypal pc pdf peace pennsylvania people per percent perfect " +
            "performance perhaps period permission person personal personnel persons pet peter phase phentermine phone phones " +
            "photo photography photos php physical pic pick pics picture pictures piece pink place placed places plan planning " +
            "plans plant plants plastic platform play played player players playing please plus pm po pocket point points poker " +
            "police policies policy political politics pool poor pop popular population porn porno port portable position " +
            "positive possible post posted poster posters posts potential power powered powerful pp practice practices pre " +
            "premium prepared present presentation presented president press pressure pretty prev prevent previous price prices " +
            "pricing primary prime print printer printing prior priority privacy private pro probably problem problems procedure " +
            "procedures process processes processing produce produced product production products professional professionals " +
            "professor profile profit program programme programming programs progress project projects promote properties " +
            "property proposed protect protection protein provide provided provider providers provides providing pst public " +
            "publication publications published publisher publishing pubmed purchase purpose purposes pussy put q quality " +
            "quantity quarter queen question questions quick quickly quite quote quotes r race racing radio random range rank " +
            "rape rate rated rates rather rating ratings ray rd re reach read reader readers reading ready real really reason " +
            "reasons receive received recent recently recipes recommend recommendations recommended record records recovery red " +
            "reduce reference references regarding region regional register registered registration regular regulations related " +
            "relations relationship release released releases relevant religion religious remember remote remove rent rental " +
            "rentals repair replies reply report reported reporting reports republic request requests require required " +
            "requirements requires research reserve reserved resolution resort resource resources respect respective response " +
            "responsibility responsible rest restaurant restaurants result results retail return returned returns revenue review " +
            "reviews rich richard right rights ring ringtones risk river road robert rock role room rooms root rose round royal " +
            "rss rule rules run running russia russian rw s sa safe safety said saint sale sales same sample samsung san santa " +
            "sat satellite saturday save savings saw say saying says sc scale schedule school schools science sciences scientific " +
            "score scott screen script se sea search searches season seattle sec second seconds secretary section sections sector " +
            "secure security see seem seems seen select selected selection self sell seller sellers selling senate send senior " +
            "sense sent sep separate september sequence series serious serve served server servers service services session set " +
            "sets setting settings seven several sex sexual sexy shall share she sheet ship shipping ships shirt shirts shoes " +
            "shop shopping shops short shot should show showing shown shows side sign signal signed significant signs silver " +
            "similar simple simply since single site sitemap sites situation six size skills skin skip small smart smith snow so " +
            "social society soft software sold solid solution solutions some someone something sometimes son song songs sony soon " +
            "sorry sort sorted soul sound source sources south southern space spain spanish special species specific specified " +
            "speed spirit sponsor sponsored sport sports spring square st staff stage stand standard standards star stars start " +
            "started starting state stated statement statements states station statistics stats status stay steel step steps " +
            "steve still stock stone stop storage store stores stories story straight strategies strategy stream street string " +
            "strong structure student students studies studio study stuff style sub subject subjects submit submitted subscribe " +
            "success successful such suggest suite summary summer sun sunday super supplied supplies supply support supported " +
            "sure surface surgery survey sweet switch system systems t table tables tag tags take taken takes taking talk talking " +
            "target task tax taxes teacher teachers teaching team teams tech technical techniques technologies technology teen " +
            "teens tel telephone television tell temperature ten term terms test testing tests texas text th than thank thanks " +
            "that the theatre their them theme themselves then theory therapy there therefore these they thing things think " +
            "thinking third this thomas those though thought thoughts thousands thread three through throughout thu thursday thus " +
            "tickets time times tips title titles tits to today together told tom too took tool tools top topic topics total " +
            "touch tour tourism tours towards town toys track trade trademarks trading traditional traffic training transfer " +
            "transport transportation travel treatment tree trial tried trip truck true trust truth try trying tue tuesday turn " +
            "turned tv two tx type types u uk un under understand understanding union unique unit united units universal " +
            "university unknown unless until up update updated updates upgrade upon upper urban url us usa usb use used useful " +
            "user username users uses using usr usually v va vacation valid valley value values van variable variety various " +
            "vegas vehicle vehicles version very vhs via vice video videos view viewed views village virginia virtual virus " +
            "vision visit visitors visual voice void vol volume vote votes vs w wa wait walk wall want wanted wants war warning " +
            "warranty was washington waste watch watches water way ways we weather web website websites wed wedding wednesday " +
            "week weekend weekly weeks weight welcome well went were west western what when where whether which while white who " +
            "whole wholesale whose why wi wide wife wild will william williams win wind window windows wine winning winter " +
            "wireless wisconsin wish with within without woman women wood word words work worked workers working works workshop " +
            "world worldwide worth would write writing written wrong wrote www x xbox xml xp xxx y yahoo year years yellow yes " +
            "yesterday yet york you young your yourself youth z zealand zip zone").Split(' '), StringComparer.OrdinalIgnoreCase);

        private sealed class Phrase
        {
            public readonly string From, To;
            public Phrase(string from, string to) { From = from; To = to; }
        }

        private sealed class FuzzyTerm
        {
            public readonly string Term, Letters;
            public readonly string[] Words;
            public FuzzyTerm(string term, string[] words)
            {
                Term = term;
                Words = words;
                Letters = string.Concat(words).ToLowerInvariant();
            }
        }

        private struct Span
        {
            public readonly int Start, End;
            public readonly bool Protected;
            public Span(int start, int end, bool isProtected = false) { Start = start; End = end; Protected = isProtected; }
        }

        private readonly bool verbatim, removeFillers, fixSelfCorrections, formatTechnicalText;
        private readonly Dictionary<string, string> snippets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<char, Phrase[]> replacements, aliases, casing;
        private readonly Dictionary<int, Dictionary<string, List<FuzzyTerm>>> fuzzy = new Dictionary<int, Dictionary<string, List<FuzzyTerm>>>();
        private readonly int maxFuzzyWords;

        public TextPipeline(TextRules rules)
        {
            rules = rules.Bounded();
            verbatim = rules.Verbatim;
            removeFillers = rules.RemoveFillers;
            fixSelfCorrections = rules.FixSelfCorrections;
            formatTechnicalText = rules.FormatTechnicalText;
            foreach (SnippetRule rule in rules.Snippets)
            {
                if (rule.Enabled && !snippets.ContainsKey(rule.Trigger)) snippets.Add(rule.Trigger, rule.Text);
            }
            List<Phrase> soundsLike = new List<Phrase>();
            List<Phrase> terms = new List<Phrase>();
            List<Phrase> inflections = new List<Phrase>();
            foreach (VocabularyRule rule in rules.Vocabulary)
            {
                if (!rule.Enabled) continue;
                terms.Add(new Phrase(rule.Term, rule.Term));
                if (IsWordCharAt(rule.Term, rule.Term.Length - 1))
                {
                    inflections.Add(new Phrase(rule.Term + "'s", rule.Term + "'s"));
                    inflections.Add(new Phrase(rule.Term + "’s", rule.Term + "’s"));
                    if (CanAddPluralS(rule.Term)) inflections.Add(new Phrase(rule.Term + "s", rule.Term + "s"));
                }
                foreach (string alias in rule.SoundsLike) soundsLike.Add(new Phrase(alias, rule.Term));
                if (!rules.FuzzyVocabulary || !AsciiPhrase.IsMatch(rule.Term)) continue;
                string[] words = rule.Term.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                FuzzyTerm term = new FuzzyTerm(rule.Term, words);
                if (term.Letters.Length < 5 || CommonWords.Contains(term.Letters)) continue;
                AddFuzzyTerm(term);
                maxFuzzyWords = Math.Max(maxFuzzyWords, words.Length);
            }
            aliases = IndexPhrases(soundsLike);
            casing = IndexPhrases(terms.Concat(inflections));
            replacements = IndexPhrases(rules.Replacements.Where(rule => rule.Enabled).Select(rule => new Phrase(rule.From, rule.To)));
        }

        public string Apply(string transcript)
        {
            if (verbatim || string.IsNullOrEmpty(transcript)) return transcript;
            string snippet;
            if (snippets.Count != 0 && snippets.TryGetValue(TrimTrigger(transcript), out snippet)) return snippet;

            string text = removeFillers && fixSelfCorrections ? FixCorrections(transcript) : transcript;
            StringBuilder result = new StringBuilder(text.Length);
            List<Span> literalSpans = new List<Span>();
            int start = 0;
            int fuzzyRemaining = MaxFuzzyReplacements;
            foreach (Match match in ProtectedText.Matches(text))
            {
                AppendProcessed(text, start, match.Index, transcript, result, literalSpans, ref fuzzyRemaining);
                string token = match.Value;
                string rewrite = null;
                if (!match.Groups["quoted"].Success && !token.Any(char.IsWhiteSpace))
                {
                    string alias = MatchWholeToken(token, aliases);
                    rewrite = MatchWholeToken(alias ?? token, replacements) ?? alias;
                }
                token = rewrite ?? token;
                literalSpans.Add(new Span(result.Length, result.Length + token.Length, rewrite == null));
                result.Append(token);
                start = match.Index + match.Length;
            }
            AppendProcessed(text, start, text.Length, transcript, result, literalSpans, ref fuzzyRemaining);
            text = Tidy(result.ToString(), literalSpans);
            return formatTechnicalText ? FormatTechnical(text, literalSpans) : text;
        }

        private void AppendProcessed(string text, int start, int end, string transcript, StringBuilder result,
            List<Span> literalSpans, ref int fuzzyRemaining)
        {
            if (start == end) return;
            string part = text.Substring(start, end - start);
            if (removeFillers) part = CleanSpeech(part, start == 0 ? transcript : null);
            part = RewritePhrases(part, aliases, null);
            List<Span> exactTerms = maxFuzzyWords > 0 && fuzzyRemaining > 0 ? new List<Span>() : null;
            part = RewritePhrases(part, casing, exactTerms);
            if (exactTerms != null) part = RewriteFuzzy(part, exactTerms, ref fuzzyRemaining);
            part = RewritePhrases(part, replacements, literalSpans, result.Length);
            result.Append(part);
        }

        private static bool CanAddPluralS(string term)
        {
            // Endings that usually take -es (including PyTorch) have no inferred plural.
            return !term.EndsWith("s", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("ch", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("sh", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("x", StringComparison.OrdinalIgnoreCase) &&
                !term.EndsWith("z", StringComparison.OrdinalIgnoreCase);
        }

        private static string Tidy(string text, List<Span> literalSpans)
        {
            literalSpans.RemoveAll(span => span.Start == span.End);
            if (literalSpans.Count == 0) return TidyPart(text, 0, text.Length);
            StringBuilder result = new StringBuilder(text.Length);
            int start = 0;
            for (int i = 0; i < literalSpans.Count; i++)
            {
                Span span = literalSpans[i];
                result.Append(TidyPart(text, start, span.Start, span.Protected));
                int outputStart = result.Length;
                result.Append(text, span.Start, span.End - span.Start);
                literalSpans[i] = new Span(outputStart, result.Length, span.Protected);
                start = span.End;
            }
            return result.Append(TidyPart(text, start, text.Length)).ToString();
        }

        private static string FormatTechnical(string text, List<Span> literalSpans)
        {
            StringBuilder result = null;
            int copied = 0;
            int spanIndex = 0;
            foreach (Match match in TechnicalText.Matches(text))
            {
                Group port = match.Groups["port"];
                Group name = match.Groups["name"];
                Group domain = match.Groups["domain"];
                while (spanIndex < literalSpans.Count && literalSpans[spanIndex].End <= match.Index) spanIndex++;
                bool blocked = false;
                for (int i = spanIndex; i < literalSpans.Count && literalSpans[i].Start < match.Index + match.Length; i++)
                {
                    Span span = literalSpans[i];
                    if (span.Protected && (Covers(span, port) || Covers(span, name) || Covers(span, domain))) continue;
                    blocked = true;
                    break;
                }
                if (blocked) continue;

                if (result == null) result = new StringBuilder(text.Length);
                result.Append(text, copied, match.Index - copied);
                if (port.Success) result.Append(match.Groups["host"].Value).Append(':').Append(port.Value);
                else if (domain.Success) result.Append(name.Value).Append('@').Append(domain.Value);
                else result.Append(match.Groups["label"].Value).Append('.').Append(match.Groups["tld"].Value.ToLowerInvariant());
                copied = match.Index + match.Length;
            }
            return result == null ? text : result.Append(text, copied, text.Length - copied).ToString();
        }

        private static bool Covers(Span span, Group group)
        {
            return group.Success && span.Start == group.Index && span.End == group.Index + group.Length;
        }

        private static string TidyPart(string text, int start, int end, bool nextIsProtected = false)
        {
            if (start == 0) while (start < end && char.IsWhiteSpace(text[start])) start++;
            if (end == text.Length) while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            return Spaces.Replace(text.Substring(start, end - start), delegate(Match match) {
                int next = start + match.Index + match.Length;
                if (next < text.Length && (next < end || !nextIsProtected) && ",.?!:;".IndexOf(text[next]) >= 0) return "";
                return match.Length == 1 ? match.Value : " ";
            });
        }

        private static string TrimTrigger(string text)
        {
            int end = text.Length;
            while (end > 0 && (char.IsWhiteSpace(text[end - 1]) || char.IsPunctuation(text[end - 1]))) end--;
            return text.Substring(0, end).TrimStart();
        }

        private enum CorrectionKind { None, Number, Weekday, Month, Name }

        private static string FixCorrections(string text)
        {
            Match first = Corrections.Match(text);
            if (!first.Success) return text;
            Match protectedMatch = ProtectedText.Match(text);
            StringBuilder result = new StringBuilder(text.Length);
            int copied = 0;
            for (Match match = first; match.Success; match = match.NextMatch())
            {
                Group before = match.Groups["before"];
                Group after = match.Groups["after"];
                CorrectionKind kind = KindOf(before.Value);
                if (kind == CorrectionKind.None || kind != KindOf(after.Value)) continue;
                if (match.Groups["shortReply"].Success &&
                    (after.Value == "I" || after.Value.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length > 3)) continue;
                while (protectedMatch.Success && (protectedMatch.Index + protectedMatch.Length <= match.Index ||
                    protectedMatch.Groups["integer"].Success))
                    protectedMatch = protectedMatch.NextMatch();
                if (protectedMatch.Success && protectedMatch.Index < after.Index + after.Length) continue;
                result.Append(text, copied, match.Index - copied);
                copied = after.Index;
            }
            return result.Append(text, copied, text.Length - copied).ToString();
        }

        private static CorrectionKind KindOf(string item)
        {
            int first = item[0] == '-' || item[0] == '+' ? 1 : 0;
            if (char.IsDigit(item[first]) || SpokenNumber.IsMatch(item)) return CorrectionKind.Number;
            if (WeekdayNames.Contains(item)) return CorrectionKind.Weekday;
            if (MonthNames.Contains(item)) return CorrectionKind.Month;
            if (char.IsUpper(item[0])) return CorrectionKind.Name;
            return CorrectionKind.None;
        }

        private static string CleanSpeech(string text, string originalStart)
        {
            string clean = Fillers.Replace(text, "");
            if (clean.Length != text.Length && clean.All(c => char.IsWhiteSpace(c) || char.IsPunctuation(c))) return "";
            clean = HyphenStutters.Replace(clean, "");
            clean = PhraseRepeats.Replace(clean, "${phrase}");
            clean = Stutters.Replace(clean, delegate(Match match) {
                string word = match.Groups["word"].Value;
                return LegitimateDoubles.Contains(word) ? word + match.Groups["second"].Value : word;
            });
            if (originalStart == null) return clean;
            int originalLetter = FirstLetter(originalStart);
            if (originalLetter < 0 || !char.IsUpper(originalStart[originalLetter])) return clean;
            int first = FirstLetter(clean);
            if (first >= 0 && char.IsLower(clean[first]))
                clean = clean.Substring(0, first) + char.ToUpperInvariant(clean[first]) + clean.Substring(first + 1);
            return clean;
        }

        private static int FirstLetter(string text)
        {
            for (int i = 0; i < text.Length; i++)
                if (char.IsLetter(text[i])) return i;
            return -1;
        }

        private static Dictionary<char, Phrase[]> IndexPhrases(IEnumerable<Phrase> phrases)
        {
            return phrases.GroupBy(phrase => char.ToUpperInvariant(phrase.From[0])).ToDictionary(
                group => group.Key, group => group.OrderByDescending(phrase => phrase.From.Length).ToArray());
        }

        private static string MatchWholeToken(string token, Dictionary<char, Phrase[]> index)
        {
            Phrase[] phrases;
            if (token.Length > 0 && index.TryGetValue(char.ToUpperInvariant(token[0]), out phrases))
                foreach (Phrase phrase in phrases)
                    if (string.Equals(token, phrase.From, StringComparison.OrdinalIgnoreCase)) return phrase.To;
            return null;
        }

        private static string RewritePhrases(string text, Dictionary<char, Phrase[]> index, List<Span> matches, int offset = 0)
        {
            if (index.Count == 0) return text;
            StringBuilder result = null;
            int copied = 0;
            for (int i = 0; i < text.Length; i++)
            {
                Phrase[] phrases;
                if (IsWordAt(text, i - 1) || !index.TryGetValue(char.ToUpperInvariant(text[i]), out phrases)) continue;
                foreach (Phrase phrase in phrases)
                {
                    int end = i + phrase.From.Length;
                    if (end > text.Length || IsWordAt(text, end)) continue;
                    if (string.Compare(text, i, phrase.From, 0, phrase.From.Length, StringComparison.OrdinalIgnoreCase) != 0) continue;
                    if (result == null) result = new StringBuilder(text.Length);
                    result.Append(text, copied, i - copied);
                    if (matches != null) matches.Add(new Span(offset + result.Length, offset + result.Length + phrase.To.Length));
                    result.Append(phrase.To);
                    copied = end;
                    i = end - 1;
                    break;
                }
            }
            return result == null ? text : result.Append(text, copied, text.Length - copied).ToString();
        }

        private static bool IsWordAt(string text, int index)
        {
            if (index < 0 || index >= text.Length) return false;
            char c = text[index];
            if (c == '\'' || c == '’') return IsWordCharAt(text, index - 1) && IsWordCharAt(text, index + 1);
            return IsWordCharAt(text, index);
        }

        private static bool IsWordCharAt(string text, int index)
        {
            if (index < 0 || index >= text.Length) return false;
            char c = text[index];
            if (char.IsLetterOrDigit(c)) return true;
            if (char.IsLowSurrogate(c) && index > 0 && char.IsHighSurrogate(text[index - 1])) index--;
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(text, index);
            return category <= UnicodeCategory.EnclosingMark || category == UnicodeCategory.DecimalDigitNumber
                || category == UnicodeCategory.ConnectorPunctuation;
        }

        private void AddFuzzyTerm(FuzzyTerm term)
        {
            Dictionary<string, List<FuzzyTerm>> codes;
            if (!fuzzy.TryGetValue(term.Words.Length, out codes))
                fuzzy.Add(term.Words.Length, codes = new Dictionary<string, List<FuzzyTerm>>(StringComparer.Ordinal));
            string code = Soundex(term.Letters);
            List<FuzzyTerm> terms;
            if (!codes.TryGetValue(code, out terms)) codes.Add(code, terms = new List<FuzzyTerm>());
            terms.Add(term);
        }

        private string RewriteFuzzy(string text, List<Span> exactTerms, ref int remaining)
        {
            StringBuilder result = null;
            StringBuilder letters = new StringBuilder();
            List<string> words = new List<string>();
            List<bool> exactWords = new List<bool>();
            // A candidate can be at most 25% longer than the longest term at a 20% distance.
            const int maxLetters = TextRules.MaxPhraseLength * 5 / 4;
            int[] row = new int[maxLetters + 1];
            int exact = 0;
            int copied = 0;
            for (Match first = AsciiWords.Match(text); first.Success && remaining > 0; first = first.NextMatch())
            {
                if (first.Index < copied || IsWordAt(text, first.Index - 1)) continue;
                while (exact < exactTerms.Count && exactTerms[exact].End <= first.Index) exact++;
                letters.Clear();
                words.Clear();
                exactWords.Clear();
                int spanIndex = exact;
                int end = first.Index;
                int bestEnd = end;
                FuzzyTerm best = null;
                for (Match word = first; word.Success && words.Count < maxFuzzyWords; word = word.NextMatch())
                {
                    if (!HorizontalSpace(text, end, word.Index)) break;
                    end = word.Index + word.Length;
                    if (IsWordAt(text, end) || letters.Length + word.Length > maxLetters) break;
                    string value = word.Value;
                    words.Add(value);
                    letters.Append(value.ToLowerInvariant());
                    while (spanIndex < exactTerms.Count && exactTerms[spanIndex].End <= word.Index) spanIndex++;
                    exactWords.Add(spanIndex < exactTerms.Count && exactTerms[spanIndex].Start < end);
                    Dictionary<string, List<FuzzyTerm>> codes;
                    if (letters.Length < 4 || !fuzzy.TryGetValue(words.Count, out codes)) continue;
                    string joined = letters.ToString();
                    if (CommonWords.Contains(joined)) continue;
                    List<FuzzyTerm> terms;
                    if (!codes.TryGetValue(Soundex(joined), out terms)) continue;
                    FuzzyTerm match = NearestTerm(terms, words, exactWords, joined, row);
                    if (match == null) continue;
                    best = match;
                    bestEnd = end;
                }
                if (best == null) continue;
                if (result == null) result = new StringBuilder(text.Length);
                result.Append(text, copied, first.Index - copied).Append(best.Term);
                copied = bestEnd;
                remaining--;
            }
            return result == null ? text : result.Append(text, copied, text.Length - copied).ToString();
        }

        private static bool HorizontalSpace(string text, int start, int end)
        {
            for (int i = start; i < end; i++)
                if (text[i] != ' ' && text[i] != '\t') return false;
            return true;
        }

        private static FuzzyTerm NearestTerm(List<FuzzyTerm> terms, List<string> words, List<bool> exactWords, string joined, int[] row)
        {
            FuzzyTerm best = null, second = null;
            int bestDistance = 0, bestLength = 1, secondDistance = 0, secondLength = 1;
            foreach (FuzzyTerm term in terms)
            {
                int length = Math.Max(term.Letters.Length, joined.Length);
                int limit = length / 5;
                if (Math.Abs(term.Letters.Length - joined.Length) > limit) continue;
                if (joined.Length == term.Letters.Length + 1 && joined[joined.Length - 1] == 's' &&
                    joined.StartsWith(term.Letters, StringComparison.Ordinal)) continue;
                if (ChangesKnownWord(term, words, exactWords)) continue;
                int distance = Levenshtein(term.Letters, joined, limit, row);
                if (distance > limit) continue;
                if (best == null || distance * bestLength < bestDistance * length)
                {
                    if (best != null && term.Term != best.Term)
                    {
                        second = best;
                        secondDistance = bestDistance;
                        secondLength = bestLength;
                    }
                    best = term;
                    bestDistance = distance;
                    bestLength = length;
                }
                else if (term.Term != best.Term && (second == null || distance * secondLength < secondDistance * length))
                {
                    second = term;
                    secondDistance = distance;
                    secondLength = length;
                }
            }
            // Compare the normalized scores exactly. A gap of 1/20 is enough.
            if (second != null && 20 * (secondDistance * bestLength - bestDistance * secondLength) < bestLength * secondLength)
                return null;
            return best;
        }

        private static bool ChangesKnownWord(FuzzyTerm term, List<string> words, List<bool> exactWords)
        {
            for (int i = 0; i < words.Count; i++)
            {
                if (exactWords[i] && words[i] != term.Words[i]) return true;
                if (CommonWords.Contains(words[i]) && !string.Equals(words[i], term.Words[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static string Soundex(string letters)
        {
            const string codes = "01230120022455012623010202";
            char[] result = { letters[0], '0', '0', '0' };
            char previous = codes[letters[0] - 'a'];
            int count = 1;
            for (int i = 1; i < letters.Length && count < result.Length; i++)
            {
                char letter = letters[i];
                if (letter == 'h' || letter == 'w') continue;
                char code = codes[letter - 'a'];
                if (code != '0' && code != previous) result[count++] = code;
                previous = code;
            }
            return new string(result);
        }

        private static int Levenshtein(string term, string input, int limit, int[] row)
        {
            for (int j = 0; j <= input.Length; j++) row[j] = j;
            for (int i = 1; i <= term.Length; i++)
            {
                int diagonal = row[0];
                row[0] = i;
                int minimum = i;
                for (int j = 1; j <= input.Length; j++)
                {
                    int above = row[j];
                    row[j] = Math.Min(Math.Min(above, row[j - 1]) + 1, diagonal + (term[i - 1] == input[j - 1] ? 0 : 1));
                    minimum = Math.Min(minimum, row[j]);
                    diagonal = above;
                }
                if (minimum > limit) return limit + 1;
            }
            return row[input.Length];
        }
    }
}
