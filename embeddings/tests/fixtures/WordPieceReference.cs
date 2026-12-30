using System.Globalization;
using System.Text;
using Xunit;

namespace Qavren.Edge.Tests.Fixtures;

/// <summary>
/// Inputs and the token ids the reference tokenizer gives them, special tokens included.
/// </summary>
/// <remarks>
/// Produced on 2026-12-30 with Hugging Face <c>tokenizers</c> 0.23.3: <c>Tokenizer.from_file</c> on
/// the <c>tokenizer.json</c> of each preset's repository at the revision its manifest pins,
/// truncation and padding off, then <c>encode(text).ids</c>. All four presets share one vocabulary
/// (SHA-256 07eced37...) and one set of tokenizer settings, and the three repositories gave
/// identical ids. Never edit an id to make a test pass: run the reference again.
/// </remarks>
internal static class WordPieceReference
{
    /// <summary>
    /// The vocabulary entries, at their real ids, that greedy matching can reach from any case
    /// below. The other lines are filler, so these tests need no model on the machine.
    /// </summary>
    private const string Entries =
        "0 [PAD]\n100 [UNK]\n101 [CLS]\n102 [SEP]\n103 [MASK]\n1002 $\n1009 +\n1019 5\n1024 :\n" +
        "1026 <\n1027 =\n1028 >\n1031 [\n1033 ]\n1034 ^\n1035 _\n1036 `\n1037 a\n1038 b\n1039 c\n" +
        "1040 d\n1041 e\n1042 f\n1043 g\n1044 h\n1045 i\n1046 j\n1047 k\n1048 l\n1049 m\n1050 n\n" +
        "1051 o\n1052 p\n1054 r\n1055 s\n1056 t\n1057 u\n1058 v\n1059 w\n1060 x\n1061 y\n1062 z\n" +
        "1064 |\n1066 ~\n1075 \u00A9\n1080 \u00B0\n1455 \u1100\n1469 \u1112\n1470 \u1161\n" +
        "1478 \u116E\n1484 \u11A8\n1485 \u11AB\n1517 \u2014\n1523 \u201C\n1524 \u201D\n" +
        "1529 \u2026\n1651 \u304B\n1746 \u4E2D\n1799 \u56FD\n1864 \u65E5\n1997 of\n1999 in\n" +
        "2004 as\n2006 on\n2009 it\n2015 ##s\n2019 an\n2022 be\n2028 one\n2033 me\n2035 all\n" +
        "2039 up\n2048 two\n2050 ##a\n2053 no\n2061 so\n2063 ##e\n2072 ##i\n2078 ##n\n2079 do\n" +
        "2080 ##o\n2093 three\n2094 ##d\n2099 ##r\n2100 ##y\n2102 ##t\n2121 ##er\n2128 re\n" +
        "2140 ##l\n2171 name\n2175 go\n2176 four\n2213 ##m\n2222 ll\n2226 ##u\n2229 ##es\n" +
        "2232 ##h\n2239 ##on\n2243 ##k\n2256 our\n2273 men\n2275 set\n2278 ##c\n2290 ##g\n2310 ve\n" +
        "2319 ##an\n2358 st\n2361 ##p\n2368 ##en\n2378 ##in\n2389 ##al\n2448 run\n2480 ##z\n" +
        "2497 ##b\n2532 ##na\n2546 ##f\n2553 case\n2572 am\n2595 ##x\n2615 ##v\n2629 ##5\n2632 al\n" +
        "2638 ##ne\n2696 ##ta\n2705 ##th\n2712 sea\n2748 yes\n2818 ##ch\n2819 ##um\n2860 ##w\n" +
        "2884 ##el\n2890 ##re\n2906 ##ar\n2919 bad\n3022 ##as\n3027 ft\n3070 ##ng\n3126 ##ur\n" +
        "3217 ##ro\n3286 ##am\n3363 ##ll\n3366 ##se\n3367 ##st\n3372 ##nt\n3388 ##et\n3449 el\n" +
        "3489 ##ke\n3501 ##j\n3512 ##ive\n3527 ##do\n3540 ##ca\n3549 ##men\n3619 ##ns\n3630 ##no\n" +
        "3672 ##ment\n3676 ##ba\n3726 ##ve\n3730 soft\n3802 et\n3945 search\n3995 ##go\n4168 ##me\n" +
        "4183 ##it\n4206 tall\n4215 ##ad\n4330 bell\n4371 ##ze\n4372 en\n4402 ##ee\n4540 ear\n" +
        "4609 ##un\n4647 bc\n4748 ad\n4765 ##ent\n4783 ##be\n4817 ##ak\n4886 ##ai\n4895 un\n" +
        "4921 iv\n4958 ep\n5243 ##ea\n5349 ##ell\n5358 ##om\n5620 ##gs\n5643 ##one\n5654 ##ang\n" +
        "5717 zero\n5753 ##tz\n5925 abc\n6187 ca\n6199 ##ft\n6254 document\n6279 ##up\n6290 ##zer\n" +
        "6300 ye\n6362 \u00B0c\n6487 rob\n6499 ##so\n6583 na\n6672 ##ye\n6820 ##ru\n7076 ##ins\n" +
        "7140 ##ou\n7367 se\n7488 snake\n7646 ##ix\n7668 cafe\n7737 ##\u00B0\n7875 ##ab\n" +
        "7905 arch\n7959 ##fe\n8093 ##hr\n8095 ##all\n8115 arc\n8162 ##our\n8525 ##tu\n8529 um\n" +
        "8670 ba\n8671 ##bel\n9024 ##bad\n9080 ##tal\n9153 ##sta\n9413 er\n9686 es\n9818 ##bc\n" +
        "9910 ##ree\n9932 ai\n9986 doc\n10085 ##oc\n10354 ##af\n10381 ch\n10624 ##ero\n10722 tu\n" +
        "10768 fe\n10841 ##cu\n11022 ##ase\n11113 ab\n11140 ##rch\n11253 ##of\n11265 ne\n11814 ix\n" +
        "11890 ##rc\n11937 ta\n12098 ar\n12155 ##wo\n12731 cu\n12835 ng\n12848 ##iv\n13129 ##nam\n" +
        "13181 ##tro\n13462 ##set\n13498 stall\n13699 ##ep\n13808 ##ake\n13887 ##trom\n13988 cum\n" +
        "14074 ##ame\n14644 ##ear\n14876 ##fo\n15068 ou\n15125 nam\n15532 ##run\n15671 ##cas\n" +
        "15687 ##strom\n15743 naive\n15794 ##oft\n16021 ins\n16215 th\n16344 ##tr\n16429 ##ob\n" +
        "16437 setup\n16500 install\n16962 db\n17076 ang\n17083 rom\n17310 ##sea\n17327 ##bell\n" +
        "17710 ke\n17712 ak\n17823 nak\n17850 hr\n17897 ##ume\n18168 om\n18382 ##case\n" +
        "18442 ##name\n18939 ##db\n19337 bel\n19413 ea\n19802 sep\n19817 tr\n20996 ro\n21358 af\n" +
        "21368 tal\n21716 ##rom\n21766 ru\n22110 rc\n23102 ##tze\n23147 ##yes\n23808 ##nst\n" +
        "23961 nt\n24185 wo\n24471 ur\n24689 caf\n24894 ##cum\n24978 ns\n25212 ee\n25222 cas\n" +
        "26416 ##nai\n27417 ##umen\n27838 ze\n27885 ob\n28177 gs\n28362 ##hre\n29546 ##tzer\n" +
        "29615 ##$\n29622 ##+\n29627 ##:\n29629 ##<\n29630 ##=\n29631 ##>\n29634 ##[\n29636 ##]\n" +
        "29637 ##^\n29638 ##_\n29639 ##`\n29641 ##|\n29643 ##~\n29652 ##\u00A9\n29991 ##\u1100\n" +
        "30005 ##\u1112\n30006 ##\u1161\n30014 ##\u116E\n30020 ##\u11A8\n30021 ##\u11AB\n" +
        "30052 ##\u2014\n30058 ##\u201C\n30059 ##\u201D\n30064 ##\u2026\n30177 ##\u304B\n" +
        "30272 ##\u4E2D\n30325 ##\u56FD\n30390 ##\u65E5\n";

    public static TheoryData<string, int[]> Cases => new()
    {
        { "snake_case_name", [101, 7488, 1035, 2553, 1035, 2171, 102] }, // underscores
        { "a$b+c<d=e>f^g`h|i~j", [101, 1037, 1002, 1038, 1009, 1039, 1026, 1040, 1027, 1041, 1028, 1042, 1034, 1043, 1036, 1044, 1064, 1045, 1066, 1046, 102] }, // ascii symbols
        { "Setup > Install\n\nRun it", [101, 16437, 1028, 16500, 2448, 2009, 102] }, // breadcrumb and body
        { "Caf\u00E9 na\u00EFve \u00C5ngstr\u00F6m", [101, 7668, 15743, 17076, 15687, 102] }, // accents
        { "Cafe\u0301", [101, 7668, 102] }, // combining accents
        { "\u4E2D\u56FDabc\u65E5", [101, 1746, 1799, 5925, 1864, 102] }, // CJK
        { "one\ttwo\r\nthree", [101, 2028, 2048, 2093, 102] }, // tab and line breaks
        { "one\u00A0two\u2028three\u3000four", [101, 2028, 2048, 2093, 2176, 102] }, // other spaces
        { "so\u00ADft\u200Bzero\uFFFDbad\u0007bell\uFEFF", [101, 3730, 6290, 16429, 4215, 17327, 102] }, // dropped characters
        { "\uD55C\uAD6D", [101, 1469, 30006, 30021, 29991, 30014, 30020, 102] }, // Hangul
        { "\u304C", [101, 1651, 102] }, // Kana with a voicing mark
        { "5\u00B0C \u00A9 x", [101, 1019, 7737, 2278, 1075, 1060, 102] }, // symbols outside ASCII
        { "a\u2260b", [101, 1037, 1027, 1038, 102] }, // decomposes to punctuation
        { "\u0130x", [101, 11814, 102] }, // dotted capital I
        { "\u201Cno\u201D \u2014 yes\u2026", [101, 1523, 2053, 1524, 1517, 2748, 1529, 102] }, // Unicode punctuation
        { "a\U00010100b", [101, 1037, 100, 1038, 102] }, // punctuation outside the BMP
        { "go \U0001F680 on", [101, 2175, 100, 2006, 102] }, // emoji
        { "a [SEP] b [sep]", [101, 1037, 102, 1038, 1031, 19802, 1033, 102] }, // special token spelling
        { "search_document: x", [101, 3945, 1035, 6254, 1024, 1060, 102] }, // nomic prefix
    };

    /// <summary>A <c>vocab.txt</c> of the real length holding <see cref="Entries"/>.</summary>
    public static MemoryStream Vocabulary()
    {
        var lines = new string[30522];
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = string.Create(CultureInfo.InvariantCulture, $"[filler{i}]");
        }

        foreach (var entry in Entries.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var space = entry.IndexOf(' ', StringComparison.Ordinal);
            lines[int.Parse(entry.AsSpan(0, space), CultureInfo.InvariantCulture)] = entry[(space + 1)..];
        }

        return new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"), writable: false);
    }
}
