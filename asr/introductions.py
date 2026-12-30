"""Conservative first-person introductions in a single Russian speech turn."""
import re


# The recognizer may omit capitals. Bare "я" or "на связи" needs a known
# nominative name: "я менеджер" and "я Ивану сказал" are common counterexamples.
_NAMES = frozenset("""
аврора агата агния адам азат александр александра алексей алена али алина алиса
алла альберт амир анастасия анатолий андрей анна антон антонина аркадий арсен
арсений артем артур ахмед богдан борис вадим валентин валентина валерий валерия
варвара василий василиса вера вероника виктор виктория виталий влад владимир
владислав владислава вячеслав галина геннадий георгий глеб григорий данил данила
даниил дарья давид денис диана дмитрий евгений евгения егор екатерина елена
елизавета жанна захар зоя иван игорь илья инна ирина камилла карина кирилл
константин кристина ксения лариса лев леонид любовь людмила максим макар маргарита
марина мария марк матвей милана михаил надежда наталия наталья никита николай
нина оксана олег ольга павел петр полина ринат роман ростислав руслан светлана
семен сергей софия софья станислав степан татьяна тимофей тимур ульяна федор
эдуард эльвира юлия юрий яна ярослав ярослава
алеша аня андрюша вадик ваня вася вика витя володя галя гриша даша дима женя
ира катя коля костя ксюша лена леша лиза люда маша миша надя настя наташа оля
паша петя рома саша света сережа слава стас таня юля юра
""".split())

_INTRO = re.compile(
    r"(?:(?:всем привет|привет|здравствуйте|добрый день|доброе утро|добрый вечер|"
    r"алло|коллеги|да)[,\s]+)*"
    r"(?P<form>меня зовут|мо[её] имя|(?:с вами )?на связи|я|это)"
    r"(?:\s*[-—–:]\s*|\s+)(?P<name>[а-яё]+(?:-[а-яё]+)?)(?=$|[\s,!?;:—–])",
    re.IGNORECASE,
)


def introduced_name(text: str) -> str | None:
    """Return one unambiguous first name, or leave the speaker numbered."""
    names = set()
    for sentence in re.split(r"[.!;\n]+|(?<=\?)", text):
        sentence = " ".join(sentence.split())
        match = _INTRO.match(sentence)
        if not match or sentence.endswith("?"):
            continue
        form, name = match.groups()
        tail = sentence[match.end():].lstrip(" ,—–").lower()
        if re.match(r"(?:и|или)\b(?! я\b)", tail):
            continue
        explicit = form.lower() in ("меня зовут", "мое имя", "моё имя")
        known = all(part in _NAMES for part in name.lower().replace("ё", "е").split("-"))
        if not known and not (explicit and name.istitle() and len(name) >= 3
                              and name.lower() not in ("коллеги", "сейчас", "завтра", "сюда", "туда")):
            continue
        # "Это Ольга" alone could just as easily introduce somebody else.
        if form.lower() == "это" and not re.match(
                r"(?:я|говорю|вас беспокоит|на связи|звоню|из отдела|здравствуйте)\b", tail):
            continue
        names.add("-".join(part.capitalize() for part in name.split("-")))
    return names.pop() if len(names) == 1 else None
