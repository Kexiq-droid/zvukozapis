"""Local voice turns and online speaker clustering, scoped to one WAV."""
from pathlib import Path

import numpy as np
import onnxruntime as ort

from introductions import introduced_name


RATE = 16000
WINDOW = 10 * RATE
HOP = 270  # Segmentation 3.0 convolution stride in waveform samples.
MARGIN = 2 * RATE
MIN_TURN = int(.42 * RATE)


def _filters():
    # Kaldi's 80 triangular filters, 20 Hz to Nyquist, on a 512-point FFT.
    bins = 1127 * np.log1p(np.fft.rfftfreq(512, 1 / RATE) / 700)
    centers = np.linspace(1127 * np.log1p(20 / 700), bins[-1], 82)
    distance = np.abs(bins[:, None] - centers[None, 1:-1])
    return np.maximum(0, 1 - distance / (centers[1] - centers[0])).astype(np.float32)


_MEL = _filters()
_WINDOW = np.hamming(400).astype(np.float32)


def _features(audio):
    """WeSpeaker log-mel filterbanks, 25 ms windows with 10 ms shift."""
    frames = np.lib.stride_tricks.sliding_window_view(audio, 400)[::160].copy()
    frames -= frames.mean(axis=1, keepdims=True)
    frames[:, 1:] -= .97 * frames[:, :-1]
    frames[:, 0] *= .03
    spectrum = np.fft.rfft(frames * _WINDOW * 32768, n=512)
    energy = (np.abs(spectrum) ** 2).astype(np.float32) @ _MEL
    log_mel = np.log(np.maximum(energy, np.finfo(np.float32).eps))
    return (log_mel - log_mel.mean(axis=0))[None, :, :]


def _normalize(vector):
    length = np.linalg.norm(vector)
    if not np.isfinite(length) or length < 1e-8:
        raise ValueError("Не удалось сравнить голоса.")
    return vector / length


class Voices:
    """Keep only a normalized centroid and introduction evidence per speaker."""

    def __init__(self):
        self.centers = []
        self.weights = []
        self.names = []
        self.previous = None

    def match(self, vector, seconds, changed, text):
        # A local change point is evidence against the previous voice. Never
        # use position in the conversation or an alternating speaker count.
        index = len(self.centers)
        if self.centers:
            scores = np.asarray(self.centers) @ vector
            if changed:
                scores[self.previous] -= .15
            best = int(scores.argmax())
            short = seconds < 1.15
            if scores[best] >= (.24 if short else .34):
                index = best
            elif short and not changed and self.previous is not None:
                index = self.previous
        weight = min(5., seconds)
        if index == len(self.centers):
            self.centers.append(vector)
            self.weights.append(weight)
            self.names.append(set())
        elif seconds >= 1.15 and float(self.centers[index] @ vector) > .27:
            old = min(25., self.weights[index])
            self.centers[index] = _normalize(self.centers[index] * old + vector * weight)
            self.weights[index] = old + weight
        self.previous = index
        name = introduced_name(text)
        names = self.names[index]
        if name:
            names.add(name)
        # Incompatible introductions are safer left as a number.
        return index + 1, next(iter(names)) if len(names) == 1 else ""


class Diarizer:
    def __init__(self):
        folder = Path(__file__).resolve().parent / "model"
        opts = ort.SessionOptions()
        opts.intra_op_num_threads = 2
        opts.inter_op_num_threads = 1
        opts.add_session_config_entry("session.intra_op.allow_spinning", "0")
        opts.add_session_config_entry("session.inter_op.allow_spinning", "0")
        self.segmentation = ort.InferenceSession(str(folder / "segmentation.onnx"), opts,
                                                 providers=["CPUExecutionProvider"])
        self.embedding = ort.InferenceSession(str(folder / "wespeaker.onnx"), opts,
                                              providers=["CPUExecutionProvider"])
        self.voices = Voices()

    def _changes(self, audio):
        # Indices 1..3 identify voices ONLY within one analysis window.
        # Ignore silence (0) and overlapping voices (4..6) at the boundary.
        x = audio - audio.mean()
        x /= max(float(x.std()), 1e-5)
        logits = self.segmentation.run(None, {"input_values": x[None, None, :]})[0][0]
        labels = logits.argmax(axis=1)
        active = np.flatnonzero((labels >= 1) & (labels <= 3))
        groups = np.split(active, np.flatnonzero(np.diff(labels[active])) + 1)
        last = None
        for group in groups:
            if len(group) < 16:
                continue
            if last is not None and labels[group[0]] != labels[last]:
                yield 495 + int(last + group[0]) * HOP // 2
            last = group[-1]

    def cuts(self, audio):
        """Split even a continuous ASR chunk when speakers take quick turns."""
        last = 0
        if len(audio) >= RATE:
            start = 0
            while True:
                end = min(len(audio), start + WINDOW)
                for point in self._changes(audio[start:end]):
                    at = start + point
                    if start and point < MARGIN:
                        continue
                    if end < len(audio) and end - at <= MARGIN:
                        continue
                    if at - last < MIN_TURN or len(audio) - at < MIN_TURN:
                        continue
                    # Move the seam to a nearby low-energy 20 ms frame.
                    region = audio[at - 1600:at + 1600].reshape(-1, 320)
                    power = np.mean(region ** 2, axis=1)
                    delta = int(np.argmin(power + power.mean() * .02 * np.abs(np.arange(10) - 4.5)))
                    last = at - 1600 + 320 * delta + 160
                    yield last
                if end == len(audio):
                    break
                start += WINDOW - 2 * MARGIN

    def _voice(self, samples):
        # Trim leading/trailing silence before computing the voice embedding.
        frames = samples[:len(samples) // 320 * 320].reshape(-1, 320)
        power = np.mean(frames ** 2, axis=1)
        speech = np.flatnonzero(power > power.max() * .001)
        if speech.size:
            samples = samples[speech[0] * 320:(speech[-1] + 1) * 320]
        seconds = len(samples) / RATE
        if seconds < .8:
            samples = np.resize(samples, int(.8 * RATE))
        vector = self.embedding.run(None, {"feats": _features(samples)})[0][0]
        return _normalize(vector), seconds

    @staticmethod
    def _pauses(samples):
        # A brief quiet gap between similar voices can be missed by the
        # change detector. Keep enough speech on both sides for comparison.
        if len(samples) < 3 * RATE:
            return
        frames = samples[:len(samples) // 160 * 160].reshape(-1, 160)
        rms = np.sqrt(np.mean(frames ** 2, axis=1))
        quiet = np.flatnonzero(rms < .025 * np.quantile(rms, .85))
        last = 0
        for gap in np.split(quiet, np.flatnonzero(np.diff(quiet) > 1) + 1):
            if gap.size < 7:
                continue
            at = int(gap[0] + gap[-1] + 1) * 80
            if min(at - last, len(samples) - at) >= RATE * 1.5:
                last = at
                yield at

    def turns(self, samples):
        """Return end offsets and voice features. Keep the ASR context across
        ordinary pauses, splitting only on evidence of a speaker change."""
        begin = 0
        for end in [*self.cuts(samples), len(samples)]:
            stops = [begin + p for p in self._pauses(samples[begin:end])]
            center = None
            duration = 0.
            for stop in stops + [end]:
                voice, seconds = self._voice(samples[begin:stop])
                if center is not None and float(center @ voice) < .27:
                    yield begin, center, duration
                    center = None
                    duration = 0.
                center = voice if center is None else _normalize(center * duration + voice * seconds)
                duration += seconds
                begin = stop
            yield end, center, duration
