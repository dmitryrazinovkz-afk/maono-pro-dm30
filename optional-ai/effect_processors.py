"""Persistent mono DSP used by the isolated worker; no device or file APIs."""
import numpy as np
import pedalboard as pb

RATE = 48000


class PhasePitch:
    """Sample-continuous phase vocoder, matching the app's existing DSP design.

    Pedalboard Rubber Band is intended for file renders: continued tiny process
    calls can return frozen warm-up audio. This vocoder owns its entire streaming
    state, so both ghost layers follow each new incoming sample.
    """
    SIZE = 1024
    STEP = 128

    def __init__(self, semitones):
        self.ratio = 2 ** (semitones / 12)
        self.window = .5 - .5 * np.cos(2 * np.pi * np.arange(self.SIZE) / self.SIZE)
        self.input = np.zeros(self.SIZE)
        self.output = np.zeros(self.STEP)
        self.accumulation = np.zeros(self.SIZE + self.STEP)
        self.last_phase = np.zeros(self.SIZE // 2 + 1)
        self.synthesis_phase = np.zeros_like(self.last_phase)
        self.bins = np.arange(self.SIZE // 2 + 1)
        destinations = (self.bins * self.ratio).astype(np.int32)
        self.valid = destinations <= self.SIZE // 2
        self.destinations = destinations[self.valid]
        self.rover = self.SIZE - self.STEP

    def process(self, audio):
        result = np.empty_like(audio)
        at = 0
        while at < len(audio):
            count = min(len(audio) - at, self.SIZE - self.rover)
            self.input[self.rover:self.rover + count] = audio[at:at + count]
            position = self.rover - (self.SIZE - self.STEP)
            result[at:at + count] = self.output[position:position + count]
            self.rover += count
            at += count
            if self.rover == self.SIZE:
                self.rover = self.SIZE - self.STEP
                self._transform()
        return result

    def _transform(self):
        spectrum = np.fft.rfft(self.input * self.window)
        amplitude = np.abs(spectrum)
        phase = np.angle(spectrum)
        expected = 2 * np.pi * self.STEP / self.SIZE
        difference = phase - self.last_phase - self.bins * expected
        self.last_phase[:] = phase
        difference -= 2 * np.pi * np.round(difference / (2 * np.pi))
        frequency = (self.bins + difference * self.SIZE / (2 * np.pi * self.STEP)) * RATE / self.SIZE
        magnitude = np.bincount(self.destinations, weights=amplitude[self.valid], minlength=len(self.bins))
        frequency_sum = np.bincount(self.destinations,
                                   weights=(frequency * self.ratio * amplitude)[self.valid],
                                   minlength=len(self.bins))
        target_frequency = np.where(magnitude > 1e-20,
                                    frequency_sum / np.maximum(magnitude, 1e-20), self.bins * RATE / self.SIZE)
        self.synthesis_phase = (self.synthesis_phase + 2 * np.pi * target_frequency * self.STEP / RATE) % (2 * np.pi)
        synthesized = magnitude * np.exp(1j * self.synthesis_phase)
        synthesized[0] = synthesized[0].real
        synthesized[-1] = synthesized[-1].real
        self.accumulation[:self.SIZE] += np.fft.irfft(synthesized, n=self.SIZE) * self.window / 3
        self.output[:] = self.accumulation[:self.STEP]
        self.accumulation[:self.SIZE] = self.accumulation[self.STEP:]
        self.accumulation[self.SIZE:] = 0
        self.input[:self.SIZE - self.STEP] = self.input[self.STEP:]


class RollingGsm:
    """Reconstruct GSM state from bounded overlapping speech history.

    The native GSM wrapper freezes after its first tiny streaming call. A 100-ms
    rolling window supplies five complete codec frames on each call. Only the
    last frame is emitted; history supplies stable resampler/predictor context.
    This avoids a fresh, context-free codec reset on every audible frame.
    """
    def __init__(self):
        self.history = np.zeros(4800, dtype=np.float32)
        self.codec = pb.GSMFullRateCompressor()

    def process(self, audio):
        count = len(audio)
        self.history[:-count] = self.history[count:]
        self.history[-count:] = audio
        result = np.asarray(self.codec(self.history, RATE, buffer_size=960, reset=True), dtype=np.float32).reshape(-1)
        if len(result) != len(self.history):
            raise RuntimeError('GSM history render returned an incomplete window')
        return result[-count:].copy()


class SampleDelay:
    """A sample-counted delay, independent of host block boundaries."""
    def __init__(self, seconds):
        self.samples = np.zeros(int(round(seconds * RATE)), dtype=np.float32)
        self.position = 0

    def process(self, audio):
        # Every delay here is longer than the fixed 960-sample worker block.
        if len(audio) > len(self.samples):
            raise ValueError('Delay input exceeds configured block capacity')
        out = np.empty_like(audio)
        first = min(len(audio), len(self.samples) - self.position)
        out[:first] = self.samples[self.position:self.position + first]
        self.samples[self.position:self.position + first] = audio[:first]
        rest = len(audio) - first
        if rest:
            out[first:] = self.samples[:rest]
            self.samples[:rest] = audio[first:]
        self.position = (self.position + len(audio)) % len(self.samples)
        return out


class EffectProcessor:
    def __init__(self, preset, input_gain_db):
        if preset not in ('Ghost', 'Telephone'):
            raise ValueError('Unknown DSP preset')
        self.preset = preset
        self.input_gain_db = input_gain_db
        self._reset()

    def _reset(self):
        self.input_gain = 10 ** (self.input_gain_db / 20)
        self.highpass = pb.Pedalboard([pb.HighpassFilter(cutoff_frequency_hz=55)])
        if self.preset == 'Ghost':
            self.low_pitch = PhasePitch(-4)
            self.high_pitch = PhasePitch(7)
            self.high_band = pb.Pedalboard([pb.HighpassFilter(cutoff_frequency_hz=350),
                                            pb.LowpassFilter(cutoff_frequency_hz=5500)])
            self.low_delay = SampleDelay(.035)
            self.high_delay = SampleDelay(.065)
            self.echoes = [(SampleDelay(seconds), gain) for seconds, gain in
                           ((.22, .42), (.46, .27), (.72, .17), (1.01, .10))]
            self.reverb = pb.Reverb(room_size=.78, damping=.50, wet_level=.23,
                                    dry_level=.80, width=.8)
        else:
            # Reuse the current Radio phrase detector and exact squelch bursts.
            # Detection uses the physical input before this preset's gain/EQ,
            # just as the built-in C# Radio does.
            from radio_squelch import Biquad, RadioSquelch
            self.detector_high = Biquad(RATE, 350, True)
            self.detector_low = Biquad(RATE, 2900, False)
            self.squelch = RadioSquelch(RATE)
            self.squelch.activate()
            self.phone = pb.Pedalboard([
                pb.HighpassFilter(cutoff_frequency_hz=400),
                pb.HighpassFilter(cutoff_frequency_hz=400),
                pb.LowpassFilter(cutoff_frequency_hz=3100),
                pb.LowpassFilter(cutoff_frequency_hz=3100),
                pb.PeakFilter(cutoff_frequency_hz=1400, gain_db=3, q=1.0),
                pb.Compressor(threshold_db=-25, ratio=6, attack_ms=2, release_ms=75),
            ])
            self.gsm = RollingGsm()

    def process(self, audio, sample_rate, *, buffer_size=960, reset=False):
        if sample_rate != RATE or buffer_size != 960 or len(audio) > 960:
            raise ValueError('DSP requires mono blocks of at most 960 samples at 48 kHz')
        if reset:
            self._reset()
        # Initial reset reaches all ordinary native filters too. Subsequent
        # blocks retain filter, compressor, delay and phase-vocoder state.
        audio = np.asarray(audio, dtype=np.float32).reshape(-1)
        signal = np.asarray(self.highpass(audio * self.input_gain, RATE, buffer_size=960,
                                          reset=reset), dtype=np.float32).reshape(-1)
        if self.preset == 'Telephone':
            filtered = np.asarray(self.phone(signal, RATE, buffer_size=960, reset=reset), dtype=np.float32).reshape(-1)
            voice = self.gsm.process(filtered)
            detection = self.detector_low.process(self.detector_high.process(audio))
            # Noise and the 120-ms voice lookahead precede the bridge's existing
            # output-volume control and final limiter; neither is applied twice.
            return self.squelch.process(audio, voice, detection)
        low = self.low_pitch.process(signal)
        high = self.high_pitch.process(signal)
        high = np.asarray(self.high_band(high, RATE, buffer_size=960, reset=reset), dtype=np.float32).reshape(-1)
        layered = signal * .65 + self.low_delay.process(low) * .42 + self.high_delay.process(high) * .23
        echoed = layered.copy()
        for delay, gain in self.echoes:
            echoed += delay.process(layered) * gain
        result = np.asarray(self.reverb(echoed, RATE, buffer_size=960, reset=reset), dtype=np.float32).reshape(-1)
        # Fixed wet-mix calibration, not the user's output-volume control. The
        # latter and the final soft limiter are applied only in the C# bridge.
        return result * .4
