"""Synthetic Russian turns only. No audio or external model needed."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "asr"))
from introductions import introduced_name


class Introductions(unittest.TestCase):
    def test_self_introduction(self):
        for text, expected in (
            ("Добрый день! Меня зовут Анна Иванова, я буду вести встречу.", "Анна"),
            ("Я — Дмитрий.", "Дмитрий"),
            ("Всем привет, я Максим!", "Максим"),
            ("Это Ольга, я звоню по поводу договора.", "Ольга"),
            ("С вами на связи Пётр Петрович.", "Пётр"),
            ("на связи алексей", "Алексей"),
            ("Моё имя — Гульназ.", "Гульназ"),
            ("меня  зовут   анна-мария", "Анна-Мария"),
            ("Я Маша. Да, я Маша.", "Маша"),
            ("Доброе утро, коллеги, я Сергей из Москвы.", "Сергей"),
            ("Меня зовут Елена, и я веду встречу.", "Елена"),
        ):
            with self.subTest(text=text):
                self.assertEqual(introduced_name(text), expected)

    def test_leave_numbered(self):
        for text in (
            "", "Я думаю, Ольга права.", "Я Ивану сказал.", "Я менеджер.",
            "Меня зовут на встречу.", "Меня зовут работать в офис.", "Меня зовут коллеги.",
            "Её зовут Мария.", "Я, Иван, услышал ваш вопрос.", "Привет, я тут.",
            "На связи Анна?", "Это Ольга, наш менеджер.", "Это Иван сказал.",
            "Сергей, на связи?", "Она сказала: «Меня зовут Маша».",
            "Как меня зовут, Иван?", "Меня зовут Анна. Я Виктор.",
            "На связи Олег и Павел.", "Он сказал, что я Дмитрий.",
        ):
            with self.subTest(text=text):
                self.assertIsNone(introduced_name(text))


if __name__ == "__main__":
    unittest.main()
