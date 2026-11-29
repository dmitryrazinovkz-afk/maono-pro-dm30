"""Faithful port of the app's existing RadioSquelch; no devices or file I/O.

The detector, seeded noise, thresholds, 120-ms lookahead and pause behavior
are intentionally shared in behavior with VoiceEffects.RadioSquelch.
"""
import math
import sys


class Biquad:
    def __init__(self, rate, frequency, high_pass):
        frequency = min(frequency, rate * .42)
        w = 2 * math.pi * frequency / rate
        c = math.cos(w)
        alpha = math.sin(w) / (2 * math.sqrt(.5))
        a0 = 1 + alpha
        self.b0 = ((1 + c) / 2 if high_pass else (1 - c) / 2) / a0
        self.b1 = (-(1 + c) if high_pass else 1 - c) / a0
        self.b2 = self.b0
        self.a1 = -2 * c / a0
        self.a2 = (1 - alpha) / a0
        self.reset()

    def tick(self, x):
        x = float(x)
        y = self.b0 * x + self.z1
        self.z1 = self.b1 * x - self.a1 * y + self.z2
        self.z2 = self.b2 * x - self.a2 * y
        return y

    def reset(self):
        self.z1 = self.z2 = 0.0

    def process(self, audio):
        import numpy as np
        return np.fromiter((self.tick(x) for x in audio), dtype=np.float64, count=len(audio))


class RadioSquelch:
    def __init__(self, rate=48000):
        self.rate = rate
        self.frame_length = max(1, round(rate * .010))
        self.hangover_length = max(1, round(rate * .500))
        self.dry_delay = [0.0] * max(1, round(rate * .120))
        self.voice_delay = [0.0] * len(self.dry_delay)
        self.background = [0.0] * 200
        self.opening_noise = self._create_noise(max(1, round(rate * .060)))
        self.closing_noise = self._create_noise(max(1, round(rate * .100)))
        self.reset()

    @property
    def delay_samples(self):
        return len(self.dry_delay)

    @property
    def burst_rms(self):
        return .0075

    @property
    def opening_threshold(self):
        return max(.00055, self.noise_floor * 1.9)

    @property
    def closing_threshold(self):
        return max(max(.00035, self.noise_floor * 1.55), self.phrase_peak * .08 if self.open else 0)

    @property
    def quiet_milliseconds(self):
        return self.quiet_samples * 1000.0 / self.rate

    @property
    def speech_open(self):
        return self.open

    def _create_noise(self, length):
        high, low = Biquad(self.rate, 500, True), Biquad(self.rate, 3100, False)
        result = [0.0] * length
        random = 0x6D2B79F5
        energy = 0.0
        for i in range(length):
            random ^= (random << 13) & 0xffffffff
            random ^= random >> 17
            random ^= (random << 5) & 0xffffffff
            envelope = math.sin(math.pi * (i + .5) / length)
            envelope *= envelope
            sample = low.tick(high.tick((random / 4294967295.0) * 2 - 1)) * envelope
            result[i] = sample
            energy += sample * sample
        scale = self.burst_rms / math.sqrt(energy / length)
        for i in range(length):
            result[i] *= scale
        return result

    def _clear_events(self):
        self.dry_delay[:] = [0.0] * len(self.dry_delay)
        self.voice_delay[:] = [0.0] * len(self.voice_delay)
        self.position = self.onset_evidence = self.quiet_samples = self.resume_mask = 0
        self.burst_position = self.pending_burst = 0
        self.delayed_dry = self.last_noise = 0.0
        self.open = False
        self.burst = None
        self.phrase_peak = self.quiet_rms_sum = 0.0
        self.quiet_rms_count = 0
        self.opening_count = self.closing_count = 0
        self.opening_completed_count = self.closing_completed_count = 0

    def reset(self):
        self._clear_events()
        self.active = False
        self.frame_count = self.observed_frames = self.signal_frames = 0
        self.background_position = self.background_count = 0
        self.frame_energy = self.detection_rms = 0.0
        self.noise_floor = .00035
        self.startup_minimum = sys.float_info.max
        self.background_candidate = .00035
        self.background[:] = [0.0] * len(self.background)

    def activate(self):
        self._clear_events()
        self.active = True

    def deactivate(self):
        self._clear_events()
        self.active = False

    def _start_burst(self, opening):
        self.burst = self.opening_noise if opening else self.closing_noise
        self.burst_opening = opening
        self.burst_position = 0
        if opening:
            self.opening_count += 1
        else:
            self.closing_count += 1

    def _begin_burst(self, opening):
        if self.burst is not None:
            self.pending_burst = 1 if opening else 2
            return
        self._start_burst(opening)

    def _learn_background(self, rms):
        if rms < .00001:
            return
        self.background[self.background_position] = rms
        self.background_position = (self.background_position + 1) % len(self.background)
        if self.background_count < len(self.background):
            self.background_count += 1
        if self.observed_frames % 10 != 0:
            return
        values = sorted(self.background[:self.background_count])
        candidate = max(.00005, min(.02, values[(self.background_count - 1) // 5]))
        self.background_candidate = candidate
        high = values[(self.background_count - 1) * 4 // 5]
        quiet_context = not self.active or (not self.open and self.onset_evidence == 0) or self.quiet_samples >= self.rate // 10
        if candidate < self.noise_floor:
            self.noise_floor += (candidate - self.noise_floor) * .45
        elif quiet_context and candidate <= self.noise_floor * 2.5:
            self.noise_floor += (candidate - self.noise_floor) * .15
        elif self.background_count >= 50 and high < .003 and high <= candidate * 1.8:
            self.noise_floor += (candidate * 1.10 - self.noise_floor) * .30
        self.noise_floor = max(.00005, min(.02, self.noise_floor))

    def _frame(self):
        rms = math.sqrt(self.frame_energy / self.frame_count)
        self.detection_rms = rms
        self.observed_frames += 1
        real_signal = rms >= .00001
        if real_signal:
            self.signal_frames += 1
            self.startup_minimum = min(self.startup_minimum, rms)
        rising_start = real_signal and self.signal_frames <= 3 and rms >= .00055 and rms > max(.00005, self.startup_minimum) * 1.6
        bootstrap_limit = .0009 if self.observed_frames >= 10 else .003
        bootstrap = real_signal and self.signal_frames <= 3 and rms <= bootstrap_limit and not rising_start
        if bootstrap:
            self.noise_floor = max(self.noise_floor, rms)
        elif rising_start:
            self.noise_floor = max(.00005, min(self.noise_floor, self.startup_minimum))
        if self.active and not bootstrap:
            if not self.open:
                self.onset_evidence = min(3, self.onset_evidence + 1) if rms >= self.opening_threshold else max(0, self.onset_evidence - 1)
                if self.onset_evidence >= 3:
                    self.open = True
                    self.quiet_samples = 0
                    self.quiet_rms_sum = 0.0
                    self.quiet_rms_count = 0
                    self.phrase_peak = rms
                    self.resume_mask = 15
                    self.onset_evidence = 0
                    self._begin_burst(True)
            else:
                self.resume_mask = ((self.resume_mask << 1) | (1 if rms >= self.closing_threshold else 0)) & 15
                if self.resume_mask.bit_count() >= 3:
                    self.quiet_samples = 0
                    self.quiet_rms_sum = 0.0
                    self.quiet_rms_count = 0
                    self.phrase_peak = max(self.phrase_peak, rms)
                else:
                    self.quiet_samples += self.frame_count
                    if rms < self.closing_threshold:
                        self.quiet_rms_sum += rms
                        self.quiet_rms_count += 1
                if self.quiet_samples >= self.hangover_length:
                    if self.quiet_rms_count > 0 and self.quiet_rms_sum / self.quiet_rms_count >= .00001:
                        self.noise_floor = max(.00005, min(.02, min(self.quiet_rms_sum / self.quiet_rms_count, self.background_candidate)))
                    self.open = False
                    self.onset_evidence = self.quiet_samples = self.resume_mask = 0
                    self._begin_burst(False)
        self._learn_background(rms)
        self.frame_count = 0
        self.frame_energy = 0.0

    def observe(self, detection_band):
        detection_band = float(detection_band)
        self.frame_energy += detection_band * detection_band
        self.frame_count += 1
        if self.frame_count >= self.frame_length:
            self._frame()

    def tick(self, raw, processed, detection_band):
        if not self.active:
            self.activate()
        self.delayed_dry = self.dry_delay[self.position]
        delayed_voice = self.voice_delay[self.position]
        self.dry_delay[self.position] = float(raw)
        self.voice_delay[self.position] = float(processed)
        self.position += 1
        if self.position == len(self.dry_delay):
            self.position = 0
        self.observe(detection_band)
        noise = 0.0
        if self.burst is not None:
            noise = self.burst[self.burst_position]
            self.burst_position += 1
            if self.burst_position == len(self.burst):
                if self.burst_opening:
                    self.opening_completed_count += 1
                else:
                    self.closing_completed_count += 1
                self.burst = None
                self.burst_position = 0
                if self.pending_burst != 0:
                    opening = self.pending_burst == 1
                    self.pending_burst = 0
                    self._start_burst(opening)
        self.last_noise = noise
        return delayed_voice + noise

    def process(self, raw, processed, detection):
        import numpy as np
        if len(raw) != len(processed) or len(raw) != len(detection):
            raise ValueError('Squelch input lengths differ')
        return np.fromiter((self.tick(a, b, c) for a, b, c in zip(raw, processed, detection)), dtype=np.float32, count=len(raw))
