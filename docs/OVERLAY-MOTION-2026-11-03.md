# Overlay motion refinement

The recording silhouette remains 132 logical pixels wide. Height changes from 36
to 37.8 in the first pass, then another 10% to 41.58 logical pixels before device-pixel rounding. A transparent 2-pixel inset
allows restrained spring motion without shifting the visible 24-pixel screen margin.
The native surface is reused during the normal recording/loading/result sequence.

Changes:

- 27 pixel-aligned rounded bars with clear gaps replace the second pass's 34 bars
  (another 20.6% fewer), with strokes 28% thicker than the first 48-bar pass in the same span. Actual
  audio levels drive their energy; a fine contour differentiates adjacent RMS samples.
- A visual-only quiet-level threshold and gentler gain curve reduce sensitivity.
  Microphone capture and transcription are unchanged.
- The follow-up restores 30% response above that calmer pass. The taller pill also
  gives the waveform more vertical range. The latest pass adds another 35% visual
  response (clamped at full scale) and lets peaks reach two logical pixels from
  the top/bottom, retaining the pill's dimensions and using 27 bars.
- The animation timer requests 15 ms frames; elapsed time, rather than tick count,
  controls the spring, crossfades and exit. Actual frame rate depends on Windows.
- Microphone samples are held between callbacks rather than replaced with zeros
  on intervening frames. A damped interpolator provides smooth response and release.
- A continuous three-dot wave replaces the wrapping five-dot loading shimmer.
- Copied results collapse into a black circle with a drawn green tick. Failures
  use a red X and retain the longer error display time. The tray menu retains the
  explanation, including when system notification balloons are disabled.
- The success circle means copied. A skipped auto-paste still leaves the text copied
  and preserves the manual-paste instruction in the tray menu and notification.
- Launch shortcut hints and actionable setup errors retain text. The overlay stays
  click-through and non-activating. No buttons or input focus were added.
- The Windows client-area animation preference disables geometry animation and
  decorative loading-dot motion. Functional microphone levels continue to update.

Validation:

- Full offline suite passed: 415 engine assertions, 372 UI checks, 61 startup checks,
  plus Core, Audio, Wiring and harness groups. One existing handoff reparse test skipped.
- UI and Wiring groups rerun after final refinements: pass, with 375 UI checks.
  Transition-opacity regressions ensure an already-visible pill never flashes
  transparent when changing state.
- Build and diff whitespace checks: pass.
- Native renderer captured 250 frames using simulated audio, with no visible window,
  microphone or provider. Recording, loading and result PNGs inspected directly.
- The spring and waveform tests cover bounded overshoot, preserved dimensions,
  bar spacing, circular completion, reduced motion and stability after delayed frames.
- Independent read-only review informed the physical-pixel alignment, shared drawing
  objects, timer interval and persistent error feedback. A proposal to restore error
  text inside the circle was rejected because it conflicts with the requested design.

Live microphone responsiveness and actual on-screen frame pacing still require user
acceptance. The desktop inspection helper was unavailable in the preceding session;
renderer capture does not establish live window appearance or timing.

## Alerts, breathing dot and paused sign (2026-12-19)

The owner asked for the reasons of warnings and failures on the pill itself. This replaces the decision
above to keep error text off the pill. Settings > General > "Show alerts on the recording pill" (on by
default) turns the alerts off and brings back the plain red X and the tray notices. The dot and the paused
sign are part of the pill either way.

Stretch:

- `PillAlertLayer` widens the pill over whatever it shows, on its own clock. The pill underneath is not
  touched, so the waveform keeps moving and the pill is the same to the pixel once the alert has gone.
- It opens on a spring with damping 0.56 and speed 17, which passes its width by about 12% and settles, and
  closes with damping 0.80 and speed 20. Its height gives way by up to 15% while it stretches.
- The text slides in 14 px from the left, fading in over 0.18 s after 0.09 s, and fades out in 0.12 s.
- A result first draws its X or tick in the circle. The pill opens 0.38 s after that, and hides as a whole
  when the text has been read.
- The widening is an even number of pixels, so the pill stays centred on the same pixels. The surface grows
  only while an alert or the sign is there, and never past the work area. The caption card does not move.
- Amber text is a warning. A failure has red text, or white text beside its red X. The border takes 55% of
  the same colour.
- While Murmur is working, the three dots move to the left end to make room for the text.

Red dot:

- It swells by 20% and back once every 2.3 s on a cosine, from 2.7 to 3.24 px radius, with its opacity
  between 0.86 and 1. Its centre moved from 16 to 14.5 px so that it stays clear of the first bar at full size.
- The breath advances only while microphone packets arrive (the last one under 0.18 s old). Otherwise it
  stands still where it is.

Paused sign: two amber bars, 2.5 x 10 px, right of the waveform. The pill widens by 18 px, 0.4 s after
typing pauses, so that a short pause does not flicker.

With Windows animations off, alerts and the sign appear and go at once, and the dot does not breathe.
Nothing runs while the pill is hidden: there is no new timer.

Pill text used a font in points on a process that already scales with the display, so it was drawn too large
above 100%. It is now set in pixels. At 100% it is the same.
