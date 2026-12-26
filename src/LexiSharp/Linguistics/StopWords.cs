using System.Collections.Frozen;

namespace LexiSharp.Linguistics;

/// <summary>
/// Built-in sets of low-information words that can be removed during tokenization.
/// </summary>
public static class StopWords
{
    // The 33 function words of the conventional English retrieval stop list, in a stable order.
    // "i" is deliberately absent: it is a word here, not a stop word, and dropping single-character
    // terms is a separate decision the tokenizer makes.
    private static readonly string[] _englishFunction =
    {
        "a", "an", "and", "are", "as", "at", "be", "but", "by",
        "for", "if", "in", "into", "is", "it", "no", "not", "of",
        "on", "or", "such", "that", "the", "their", "then", "there",
        "these", "they", "this", "to", "was", "will", "with",
    };

    // Terrier 5.11 stopword-list.txt, 733 words, verbatim in source order (md5 of the raw file
    // 83aa2847fd2ea1ec104b700932b6b7a4). Hyphenated entries are published as-is.
    private static readonly string[] _terrier =
    {
        "x", "y", "your", "yours", "yourself", "yourselves", "you", "yond", "yonder", "yon", "ye", "yet",
        "z", "zillion", "j", "u", "umpteen", "usually", "us", "username", "uponed", "upons", "uponing", "upon",
        "ups", "upping", "upped", "up", "unto", "until", "unless", "unlike", "unliker", "unlikest", "under", "underneath",
        "use", "used", "usedest", "r", "rath", "rather", "rathest", "rathe", "re", "relate", "related", "relatively",
        "regarding", "really", "res", "respecting", "respectively", "q", "quite", "que", "qua", "n", "neither", "neaths",
        "neath", "nethe", "nethermost", "necessary", "necessariest", "necessarier", "never", "nevertheless", "nigh", "nighest", "nigher", "nine",
        "noone", "nobody", "nobodies", "nowhere", "nowheres", "no", "noes", "nor", "nos", "no-one", "none", "not",
        "notwithstanding", "nothings", "nothing", "nathless", "natheless", "t", "ten", "tills", "till", "tilled", "tilling", "to",
        "towards", "toward", "towardest", "towarder", "together", "too", "thy", "thyself", "thus", "than", "that", "those",
        "thou", "though", "thous", "thouses", "thoroughest", "thorougher", "thorough", "thoroughly", "thru", "thruer", "thruest", "thro",
        "through", "throughout", "throughest", "througher", "thine", "this", "thises", "they", "thee", "the", "then", "thence",
        "thenest", "thener", "them", "themselves", "these", "therer", "there", "thereby", "therest", "thereafter", "therein", "thereupon",
        "therefore", "their", "theirs", "thing", "things", "three", "two", "o", "oh", "owt", "owning", "owned",
        "own", "owns", "others", "other", "otherwise", "otherwisest", "otherwiser", "of", "often", "oftener", "oftenest", "off",
        "offs", "offest", "one", "ought", "oughts", "our", "ours", "ourselves", "ourself", "out", "outest", "outed",
        "outwith", "outs", "outside", "over", "overallest", "overaller", "overalls", "overall", "overs", "or", "orer", "orest",
        "on", "oneself", "onest", "ons", "onto", "a", "atween", "at", "athwart", "atop", "afore", "afterward",
        "afterwards", "after", "afterest", "afterer", "ain", "an", "any", "anything", "anybody", "anyone", "anyhow", "anywhere",
        "anent", "anear", "and", "andor", "another", "around", "ares", "are", "aest", "aer", "against", "again",
        "accordingly", "abaft", "abafter", "abaftest", "abovest", "above", "abover", "abouter", "aboutest", "about", "aid", "amidst",
        "amid", "among", "amongst", "apartest", "aparter", "apart", "appeared", "appears", "appear", "appearing", "appropriating", "appropriate",
        "appropriatest", "appropriates", "appropriater", "appropriated", "already", "always", "also", "along", "alongside", "although", "almost", "all",
        "allest", "aller", "allyou", "alls", "albeit", "awfully", "as", "aside", "asides", "aslant", "ases", "astrider",
        "astride", "astridest", "astraddlest", "astraddler", "astraddle", "availablest", "availabler", "available", "aughts", "aught", "vs", "v",
        "variousest", "variouser", "various", "via", "vis-a-vis", "vis-a-viser", "vis-a-visest", "viz", "very", "veriest", "verier", "versus",
        "k", "g", "go", "gone", "good", "got", "gotta", "gotten", "get", "gets", "getting", "b",
        "by", "byandby", "by-and-by", "bist", "both", "but", "buts", "be", "beyond", "because", "became", "becomes",
        "become", "becoming", "becomings", "becominger", "becomingest", "behind", "behinds", "before", "beforehand", "beforehandest", "beforehander", "bettered",
        "betters", "better", "bettering", "betwixt", "between", "beneath", "been", "below", "besides", "beside", "m", "my",
        "myself", "mucher", "muchest", "much", "must", "musts", "musths", "musth", "main", "make", "mayest", "many",
        "mauger", "maugre", "me", "meanwhiles", "meanwhile", "mostly", "most", "moreover", "more", "might", "mights", "midst",
        "midsts", "h", "huh", "humph", "he", "hers", "herself", "her", "hereby", "herein", "hereafters", "hereafter",
        "hereupon", "hence", "hadst", "had", "having", "haves", "have", "has", "hast", "hardly", "hae", "hath",
        "him", "himself", "hither", "hitherest", "hitherer", "his", "how-do-you-do", "however", "how", "howbeit", "howdoyoudo", "hoos",
        "hoo", "w", "woulded", "woulding", "would", "woulds", "was", "wast", "we", "wert", "were", "with",
        "withal", "without", "within", "why", "what", "whatever", "whateverer", "whateverest", "whatsoeverer", "whatsoeverest", "whatsoever", "whence",
        "whencesoever", "whenever", "whensoever", "when", "whenas", "whether", "wheen", "whereto", "whereupon", "wherever", "whereon", "whereof",
        "where", "whereby", "wherewithal", "wherewith", "whereinto", "wherein", "whereafter", "whereas", "wheresoever", "wherefrom", "which", "whichever",
        "whichsoever", "whilst", "while", "whiles", "whithersoever", "whither", "whoever", "whosoever", "whoso", "whose", "whomever", "s",
        "syne", "syn", "shalling", "shall", "shalled", "shalls", "shoulding", "should", "shoulded", "shoulds", "she", "sayyid",
        "sayid", "said", "saider", "saidest", "same", "samest", "sames", "samer", "saved", "sans", "sanses", "sanserifs",
        "sanserif", "so", "soer", "soest", "sobeit", "someone", "somebody", "somehow", "some", "somewhere", "somewhat", "something",
        "sometimest", "sometimes", "sometimer", "sometime", "several", "severaler", "severalest", "serious", "seriousest", "seriouser", "senza", "send",
        "sent", "seem", "seems", "seemed", "seemingest", "seeminger", "seemings", "seven", "summat", "sups", "sup", "supping",
        "supped", "such", "since", "sine", "sines", "sith", "six", "stop", "stopped", "p", "plaintiff", "plenty",
        "plenties", "please", "pleased", "pleases", "per", "perhaps", "particulars", "particularly", "particular", "particularest", "particularer", "pro",
        "providing", "provides", "provided", "provide", "probably", "l", "layabout", "layabouts", "latter", "latterest", "latterer", "latterly",
        "latters", "lots", "lotting", "lotted", "lot", "lest", "less", "ie", "ifs", "if", "i", "info",
        "information", "itself", "its", "it", "is", "idem", "idemer", "idemest", "immediate", "immediately", "immediatest", "immediater",
        "in", "inwards", "inwardest", "inwarder", "inward", "inasmuch", "into", "instead", "insofar", "indicates", "indicated", "indicate",
        "indicating", "indeed", "inc", "f", "fact", "facts", "fs", "figupon", "figupons", "figuponing", "figuponed", "few",
        "fewer", "fewest", "frae", "from", "failing", "failings", "five", "furthers", "furtherer", "furthered", "furtherest", "further",
        "furthering", "furthermore", "fourscore", "followthrough", "for", "forwhy", "fornenst", "formerly", "former", "formerer", "formerest", "formers",
        "forbye", "forby", "fore", "forever", "forer", "fores", "four", "d", "ddays", "dday", "do", "doing",
        "doings", "doe", "does", "doth", "downwarder", "downwardest", "downward", "downwards", "downs", "done", "doner", "dones",
        "donest", "dos", "dost", "did", "differentest", "differenter", "different", "describing", "describe", "describes", "described", "despiting",
        "despites", "despited", "despite", "during", "c", "cum", "circa", "chez", "cer", "certain", "certainest", "certainer",
        "cest", "canst", "cannot", "cant", "cants", "canting", "cantest", "canted", "co", "could", "couldst", "comeon",
        "comeons", "come-ons", "come-on", "concerning", "concerninger", "concerningest", "consequently", "considering", "e", "eg", "eight", "either",
        "even", "evens", "evenser", "evensest", "evened", "evenest", "ever", "everyone", "everything", "everybody", "everywhere", "every",
        "ere", "each", "et", "etc", "elsewhere", "else", "ex", "excepted", "excepts", "except", "excepting", "exes",
        "enough",
    };

    private static readonly string[] _english =
    {
        "a", "about", "above", "after", "again", "against", "all", "am", "an",
        "and", "any", "are", "as", "at", "be", "because", "been", "before",
        "being", "below", "between", "both", "but", "by", "can", "did", "do",
        "does", "doing", "down", "during", "each", "few", "for", "from", "further",
        "had", "has", "have", "having", "he", "her", "here", "hers", "herself",
        "him", "himself", "his", "how", "i", "if", "in", "into", "is", "it",
        "its", "itself", "just", "me", "more", "most", "my", "myself", "no",
        "nor", "not", "now", "of", "off", "on", "once", "only", "or", "other",
        "our", "ours", "ourselves", "out", "over", "own", "same", "she",
        "should", "so", "some", "such", "than", "that", "the", "their", "theirs",
        "them", "themselves", "then", "there", "these", "they", "this", "those",
        "through", "to", "too", "under", "until", "up", "very", "was", "we",
        "were", "what", "when", "where", "which", "while", "who", "whom", "why",
        "will", "with", "you", "your", "yours", "yourself", "yourselves",
    };


    /// <summary>
    /// The French stop word list published with the Snowball French stemmer: 154 words of grammar
    /// and conjugation, so that a French index has the same treatment the English one does and
    /// the caller does not have to go looking for a list to pair with <see cref="FrenchStemmer"/>.
    /// </summary>
    /// <remarks>
    /// Taken verbatim from <see href="https://snowballstem.org/algorithms/french/stop.txt">the
    /// project's own stop file</see>, in the source's order (md5
    /// <c>c2034e54065b709e5b4c7557dfe14892</c>). It is one list and not a choice of two, because
    /// there is no published baseline in this repository whose analysis depends on French words
    /// being kept — which is the whole reason <see cref="EnglishFunction"/> exists and is not the
    /// default. Where the source comments a word out because it is a homonym of an ordinary noun
    /// (<c>son</c>, <c>est</c>, <c>as</c>, <c>avions</c>), it stays out: keeping them would drop
    /// content words from an index to remove function words.
    /// </remarks>
    private static readonly string[] _french =
    {
        "au", "aux", "avec", "ce", "ces", "dans", "de", "des",
        "du", "elle", "en", "et", "eux", "il", "je", "la",
        "le", "leur", "lui", "ma", "mais", "me", "même", "mes",
        "moi", "mon", "ne", "nos", "notre", "nous", "on", "ou",
        "par", "pas", "pour", "qu", "que", "qui", "sa", "se",
        "ses", "sur", "ta", "te", "tes", "toi", "ton", "tu",
        "un", "une", "vos", "votre", "vous", "c", "d", "j",
        "l", "à", "m", "n", "s", "t", "y", "étée",
        "étées", "étant", "suis", "es", "êtes", "sont", "serai", "seras",
        "sera", "serons", "serez", "seront", "serais", "serait", "serions", "seriez",
        "seraient", "étais", "était", "étions", "étiez", "étaient", "fus", "fut",
        "fûmes", "fûtes", "furent", "sois", "soit", "soyons", "soyez", "soient",
        "fusse", "fusses", "fussions", "fussiez", "fussent", "ayant", "eu", "eue",
        "eues", "eus", "ai", "avons", "avez", "ont", "aurai", "aurons",
        "aurez", "auront", "aurais", "aurait", "aurions", "auriez", "auraient", "avais",
        "avait", "aviez", "avaient", "eut", "eûmes", "eûtes", "eurent", "aie",
        "aies", "ait", "ayons", "ayez", "aient", "eusse", "eusses", "eût",
        "eussions", "eussiez", "eussent", "ceci", "cela", "celà", "cet", "cette",
        "ici", "ils", "les", "leurs", "quel", "quels", "quelle", "quelles",
        "sans", "soi",
    };

    /// <summary>
    /// The French stop word list published with the Snowball French stemmer.
    /// </summary>
    public static IReadOnlySet<string> French { get; } = CreateFrench();

    private static IReadOnlySet<string> CreateFrench() =>
        _french.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// A compact English stop word list (function words: articles, pronouns, conjugations,
    /// auxiliaries, common prepositions).
    /// </summary>
    public static IReadOnlySet<string> English { get; } = CreateEnglish();

    /// <summary>
    /// A short English stop word list: 33 function words, and nothing else. Ship it when an index
    /// has to be comparable with a published BM25 measurement — the conventional English analysis
    /// most of those numbers were produced with is a stemmer plus a list of this size, and
    /// <see cref="English"/> is a different, larger list that produces a measurably different index.
    /// </summary>
    /// <remarks>
    /// The two lists are not interchangeable, and the difference is not a rounding detail. Measured
    /// over the NFCorpus corpus, indexing with this set holds 655,155 terms against the 637,485 a
    /// published reference index of the same corpus holds (+2.8%); <see cref="English"/> holds
    /// 564,709, which is 11.4% short of it. BM25 effectiveness is only comparable across two runs
    /// whose analysis agrees, so a comparison against a published figure should use this set, not
    /// <see cref="English"/>. It is exposed by name rather than made the default, because changing
    /// the default list would invalidate every recorded baseline in this repository.
    /// </remarks>
    public static IReadOnlySet<string> EnglishFunction { get; } = CreateEnglishFunction();

    private static IReadOnlySet<string> CreateEnglishFunction() =>
        _englishFunction.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The 733-word English stop word list shipped as Terrier 5.11's <c>stopword-list.txt</c>, the
    /// default analysis PyTerrier uses.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Pair it with <see cref="PorterStemmer"/> and <see cref="TokenizerOptions.RemoveStopWords"/> to
    /// compare against Terrier/PyTerrier on equal terms. It is a different convention from
    /// <see cref="EnglishFunction"/>: the 33-word Lucene list keeps question words such as
    /// <c>what</c>, <c>how</c> and <c>does</c> that this list removes, and it omits <c>will</c>,
    /// which the Lucene list removes (32 of the 33 words overlap). Measured on BEIR TREC-COVID
    /// (171,332 documents, 50 questions, 66,336 judgments), swapping the Lucene list for this one
    /// moved R@1000 from 0.4099 to 0.4591 against Terrier's 0.4593, and MAP@1000 from 0.1997 to
    /// 0.2358 against 0.2292 — the list was the gap, not the BM25 formula. It is opt-in and not the
    /// default, like <see cref="EnglishFunction"/>.
    /// </para>
    /// <para>
    /// The list is verbatim from Terrier 5.11: 733 unique lowercase words, including its published
    /// hyphenated entries. Its 33-word counterpart is <see cref="EnglishFunction"/>; the wider
    /// generic list is <see cref="English"/>.
    /// </para>
    /// </remarks>
    public static IReadOnlySet<string> Terrier { get; } = CreateTerrier();

    private static IReadOnlySet<string> CreateTerrier() => _terrier.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns a custom set from the given words (expected lowercase).</summary>
    public static IReadOnlySet<string> Create(params string[] words) =>
        words.ToFrozenSet(StringComparer.Ordinal);

    private static IReadOnlySet<string> CreateEnglish() =>
        _english.ToFrozenSet(StringComparer.Ordinal);
}