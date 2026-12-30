"""Offline and live Russian transcription worker.

Launch with python -I -u worker.py recording.wav [--live]. Live mode follows
the app's growing PCM data. Send "finish\n" on stdin after closing the WAV,
or close stdin without that command to cancel. The launcher can also set
MEETING_ASR_STDIN=1 to cancel any job on EOF. All stdout events are UTF-8,
tab-separated lines. 'turn' commits a timed speaker id, current name and
text, 'segment' commits plain text, 'partial' replaces the current draft.
Timestamps are milliseconds from the start of this WAV.
"""
import os
from pathlib import Path
import struct
import sys
import threading

import numpy as np


RATE = 16000
FRAME = RATE // 50                 # 20 ms
PRE_ROLL = 12                      # 240 ms
PAUSE = 30                         # 600 ms
MAX_FRAMES = 18 * 50
PREVIEW_INTERVAL = RATE * 3 // 2
MIN_RMS = 0.00015


def emit(*fields):
    print(*(" ".join(str(f).split()) for f in fields), sep="\t", flush=True)


class Control:
    def __init__(self, live=True):
        self.live = live
        self.finish = threading.Event()
        self.cancelled = False

    def watch(self):
        # A daemon blocked on sys.stdin's buffered reader can stop Python
        # shutting down cleanly after an error. Read the raw pipe instead.
        command = b""
        try:
            while b"\n" not in command and len(command) < 128:
                data = os.read(0, 128)
                if not data:
                    break
                command += data
        except OSError:
            pass
        command = command.decode("utf-8-sig", "replace").strip().lower()
        self.cancelled = not self.live or command != "finish"
        self.finish.set()
        if not self.cancelled and os.environ.get("MEETING_ASR_STDIN") == "1":
            # The launcher keeps its pipe open even after 'finish'. Closing
            # it cancels processing of any backlog left at the end of a call.
            try:
                os.read(0, 1)
            except OSError:
                pass
            self.cancelled = True


def read_header(wav):
    header = wav.read(12)
    if header[:4] != b"RIFF" or header[8:12] != b"WAVE":
        raise ValueError("Ожидается файл WAV.")
    rate = None
    while True:
        chunk = wav.read(8)
        if len(chunk) != 8:
            raise ValueError("Не найден аудиопоток WAV.")
        name, size = struct.unpack("<4sI", chunk)
        if name == b"data" and rate:
            return rate, size
        if name == b"fmt " and size >= 16:
            fields = wav.read(16)
            if len(fields) != 16:
                raise ValueError("Повреждён заголовок WAV.")
            fmt, channels, rate, _, stride, bits = struct.unpack("<HHIIHH", fields)
            if (fmt, channels, stride, bits) != (1, 1, 2, 16) or rate not in (16000, 48000):
                raise ValueError("Нужен монофайл WAV PCM 16 бит, 48 или 16 кГц.")
            size -= 16
        wav.seek(size + (size & 1), os.SEEK_CUR)


class Resampler:
    """48 to 16 kHz, retaining FIR history across reads and removing delay."""

    def __init__(self, rate):
        self.rate = rate
        # 97-tap windowed sinc, 7 kHz cutoff. The 48-sample group delay
        # is an integer multiple of the decimation factor.
        kernel = np.sinc(np.arange(-48, 49) * (14000 / 48000)) * np.hamming(97)
        self.kernel = (kernel / kernel.sum()).astype(np.float32)
        self.history = np.zeros(48, dtype=np.float32)

    def convert(self, raw, final):
        samples = np.frombuffer(raw, dtype="<i2").astype(np.float32) / 32768
        if self.rate == RATE:
            return samples
        # All non-final input blocks contain a whole number of 20 ms frames.
        data = np.concatenate((self.history, samples))
        if final:
            data = np.pad(data, (0, 48))
        self.history = data[-96:].copy()
        if len(data) < 97:
            return np.empty(0, dtype=np.float32)
        result = np.convolve(data, self.kernel, "valid")[::3]
        return np.clip(result, -1, 1)


class Segmenter:
    def __init__(self, model, send, speakers=None):
        self.model = model
        self.send = send
        self.speakers = speakers
        self.samples = np.empty(0, dtype=np.float32)
        self.offset = 0
        self.last_preview = 0
        self.draft = ""

    def discard(self, count):
        self.offset += count
        self.samples = self.samples[count:]
        self.last_preview = max(self.last_preview, self.offset)

    def recognize(self, data):
        count = len(data)
        data = data - data.mean()
        peak = float(np.max(np.abs(data)))
        text = ""
        if peak >= MIN_RMS and count >= FRAME * 3:
            # Keep even soft voices, but do not amplify digital silence.
            if peak < 0.15:
                data *= min(30, 0.25 / peak)
            elif peak > 1:
                data /= peak
            if count < RATE // 2:
                data = np.pad(data, (0, RATE // 2 - count))
            text = self.model.recognize(data).strip()
        return text

    def plain(self, error):
        print("Diarization:", error, file=sys.stderr)
        self.speakers = None
        self.send("plain")

    def decode(self, count, commit):
        start = self.offset * 1000 // RATE
        if commit:
            turns = [(count, None, 0.)]
            if self.speakers is not None and count >= FRAME * 3:
                try:
                    turns = list(self.speakers.turns(self.samples[:count]))
                except Exception as error:
                    self.plain(error)
            begin = 0
            emitted = False
            for stop, voice, seconds in turns:
                part = self.samples[begin:stop]
                text = self.recognize(part)
                end = ((self.offset + stop) * 1000 + RATE - 1) // RATE
                if text:
                    if self.speakers is not None:
                        try:
                            speaker, name = self.speakers.voices.match(voice, seconds, emitted, text)
                        except Exception as error:
                            self.plain(error)
                    if self.speakers is None:
                        self.send("segment", start, end, text)
                    else:
                        self.send("turn", start, end, speaker, name, text)
                    emitted = True
                begin, start = stop, end
            if not emitted and self.draft:
                self.send("partial", start, "")
            self.draft = ""
            self.discard(count)
            self.last_preview = self.offset
        else:
            text = self.recognize(self.samples[:count])
            self.last_preview = self.offset + count
            if text != self.draft:
                self.send("partial", start, text)
                self.draft = text

    @staticmethod
    def boundary(rms):
        # Use a relative threshold only for locating a pause. Leading and
        # trailing speech is retained even if it is much quieter than this.
        threshold = max(MIN_RMS, min(.003, .075 * np.quantile(rms, .85)))
        active = np.flatnonzero(rms >= threshold)
        if active.size:
            gaps = np.diff(active, append=len(rms)) - 1
            pauses = np.flatnonzero(gaps >= PAUSE)
            if pauses.size:
                return int(active[pauses[0]]) + 1 + PAUSE // 2
        if len(rms) >= MAX_FRAMES:
            # Continuous speech: choose a quiet 80 ms window near the limit.
            start = MAX_FRAMES - 3 * 50
            valleys = np.convolve(rms[start:MAX_FRAMES], np.ones(4), "valid")
            return start + int(np.argmin(valleys)) + 2
        return 0

    def feed(self, samples, *, preview=False, final=False):
        self.samples = np.concatenate((self.samples, samples))
        while len(self.samples):
            n = len(self.samples)
            full = np.pad(self.samples, (0, (-n) % FRAME))
            rms = np.sqrt(np.mean(full.reshape(-1, FRAME) ** 2, axis=1))
            active = np.flatnonzero(rms >= MIN_RMS)
            if not active.size:
                self.discard(n if final else max(0, len(rms) - PRE_ROLL - 1) * FRAME)
                break
            leading = max(0, int(active[0]) - PRE_ROLL)
            if leading:
                self.discard(leading * FRAME)
                rms = rms[leading:]
            cut = self.boundary(rms)
            if cut:
                self.decode(cut * FRAME, True)
                continue
            if final:
                self.decode(len(self.samples), True)
            elif preview and self.offset + len(self.samples) - self.last_preview >= PREVIEW_INTERVAL:
                self.decode(len(self.samples), False)
            break


def transcribe(path, model, control=None, send=emit, speakers=None):
    """Stream without loading the complete meeting, even if it lasts hours."""
    live = control is not None and control.live
    with open(path, "rb", buffering=0) as wav:
        rate, size = read_header(wav)
        resampler = Resampler(rate)
        segments = Segmenter(model, send, speakers)
        payload = wav.tell()
        frame_bytes = 2 * rate // 50
        block_bytes = 16 * frame_bytes
        previous = -1
        send("ready")
        while True:
            finishing = not live or control.finish.is_set()
            if control is not None and control.cancelled:
                return
            # During capture the RIFF size can trail the actual file by one
            # checkpoint. Sample finish *before* size so a stop cannot drop
            # the last write if it races with this poll.
            total = os.fstat(wav.fileno()).st_size - payload
            if not live:
                total = min(total, size)
            left = total - (wav.tell() - payload)
            if left < 0 or (finishing and left % 2):
                raise ValueError("Неполный аудиопоток WAV.")
            count = min(left, block_bytes)
            if not finishing:
                count -= count % frame_bytes
                if count == 0:
                    control.finish.wait(.08)
                    continue
            final = finishing and count == left
            raw = wav.read(count)
            if len(raw) != count:
                raise ValueError("Файл изменился во время расшифровки.")
            samples = resampler.convert(raw, final)
            segments.feed(samples, final=final,
                          preview=not finishing and left <= block_bytes)
            if not live:
                percent = 100 if final else (wav.tell() - payload) * 100 // total
                if percent != previous:
                    send("progress", percent)
                    previous = percent
            if final:
                send("done")
                return


def main():
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    try:
        if len(sys.argv) not in (2, 3) or (len(sys.argv) == 3 and sys.argv[2] != "--live"):
            raise ValueError("Укажите файл WAV и при необходимости --live.")
        control = None
        live = len(sys.argv) == 3
        if live or os.environ.get("MEETING_ASR_STDIN") == "1":
            control = Control(live)
            threading.Thread(target=control.watch, daemon=True).start()
        sys.path.insert(0, str(Path(__file__).resolve().parent))
        from recognizer import Recognizer
        if control is not None and control.cancelled:
            return 0
        model = Recognizer()
        try:
            from speakers import Diarizer
            speakers = Diarizer()
        except Exception as error:
            print("Diarization:", error, file=sys.stderr)
            emit("plain")
            speakers = None
        transcribe(sys.argv[1], model, control, speakers=speakers)
        return 0
    except Exception as exc:
        emit("error", str(exc) or type(exc).__name__)
        return 1


if __name__ == "__main__":
    sys.exit(main())
