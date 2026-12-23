using System.Linq;

namespace RecursiveAI.OneMedia;

// Language tags (BCP 47) where a container has room for three letters only.
internal static class LanguageTags
{
    // ISO 639-1 two-letter codes, the withdrawn ones included, with the ISO 639-2/T code of the same language.
    private const string TwoLetter =
        "aa:aar ab:abk ae:ave af:afr ak:aka am:amh an:arg ar:ara as:asm av:ava ay:aym az:aze ba:bak be:bel bg:bul bi:bis bm:bam bn:ben bo:bod " +
        "br:bre bs:bos ca:cat ce:che ch:cha co:cos cr:cre cs:ces cu:chu cv:chv cy:cym da:dan de:deu dv:div dz:dzo ee:ewe el:ell en:eng eo:epo " +
        "es:spa et:est eu:eus fa:fas ff:ful fi:fin fj:fij fo:fao fr:fra fy:fry ga:gle gd:gla gl:glg gn:grn gu:guj gv:glv ha:hau he:heb hi:hin " +
        "ho:hmo hr:hrv ht:hat hu:hun hy:hye hz:her ia:ina id:ind ie:ile ig:ibo ii:iii ik:ipk io:ido is:isl it:ita iu:iku ja:jpn jv:jav ka:kat " +
        "kg:kon ki:kik kj:kua kk:kaz kl:kal km:khm kn:kan ko:kor kr:kau ks:kas ku:kur kv:kom kw:cor ky:kir la:lat lb:ltz lg:lug li:lim ln:lin " +
        "lo:lao lt:lit lu:lub lv:lav mg:mlg mh:mah mi:mri mk:mkd ml:mal mn:mon mr:mar ms:msa mt:mlt my:mya na:nau nb:nob nd:nde ne:nep ng:ndo " +
        "nl:nld nn:nno no:nor nr:nbl nv:nav ny:nya oc:oci oj:oji om:orm or:ori os:oss pa:pan pi:pli pl:pol ps:pus pt:por qu:que rm:roh rn:run " +
        "ro:ron ru:rus rw:kin sa:san sc:srd sd:snd se:sme sg:sag si:sin sk:slk sl:slv sm:smo sn:sna so:som sq:sqi sr:srp ss:ssw st:sot su:sun " +
        "sv:swe sw:swa ta:tam te:tel tg:tgk th:tha ti:tir tk:tuk tl:tgl tn:tsn to:ton tr:tur ts:tso tt:tat tw:twi ty:tah ug:uig uk:ukr ur:urd " +
        "uz:uzb ve:ven vi:vie vo:vol wa:wln wo:wol xh:xho yi:yid yo:yor za:zha zh:zho zu:zul in:ind iw:heb ji:yid jw:jav mo:ron ";

    // True for letters, digits and hyphens in subtags of one to eight, starting with a letter: what "elng" can carry. Its header code is the
    // primary subtag when that has three letters, its ISO 639-2/T code when it has two, else null.
    public static bool TryParse(string? tag, out string? threeLetter)
    {
        threeLetter = null;
        if (tag is not { Length: > 0 and <= 255 } || !char.IsAsciiLetter(tag[0]))
        {
            return false;
        }

        int run = 0;
        foreach (char c in tag)
        {
            if (c == '-' ? run == 0 : !char.IsAsciiLetterOrDigit(c) || run == 8)
            {
                return false;
            }

            run = c == '-' ? 0 : run + 1;
        }

        if (run == 0)
        {
            return false;
        }

        int dash = tag.IndexOf('-', StringComparison.Ordinal);
        string primary = (dash < 0 ? tag : tag[..dash]).ToLowerInvariant();
        if (primary.Length == 3 && primary.All(char.IsAsciiLetterLower))
        {
            threeLetter = primary;
        }
        else if (primary.Length == 2)
        {
            int at = TwoLetter.IndexOf(primary + ":", StringComparison.Ordinal);
            threeLetter = at < 0 ? null : TwoLetter.Substring(at + 3, 3);
        }

        return true;
    }
}
