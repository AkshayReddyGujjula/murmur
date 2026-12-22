Murmur 0.4.2 for Windows 10 and 11 (64-bit). This is beta software.

## What's new in 0.4.2

- **Live typing keeps going on a busy PC.** Typing as you speak no longer stops for the rest of a dictation when your PC is very busy or its memory is almost full: it slows down if it has to, keeps going and catches up. In our simulated tests of a PC running five times slower than normal, the longest wait for new words fell from 44 seconds to under 5 seconds for a typical dictation.
- **Faster live words on a fully busy PC.** In a test with the PC working at full stretch (measured on one of our PCs), live words arrived about 4 times faster than in 0.4.1.
- **More accurate meetings and audio files.** Recordings are now transcribed about as accurately as dictation, and any parts that fail are tried again. In our test with a quiet recording (where quiet voices and long pauses used to be the weak spot), wrong words fell from about 22 in 100 to about 9 in 100.
- **Better handling when memory is almost full.** Murmur now keeps using the better speech model for longer when memory is tight. If there really is no room left, it switches to the smaller speech model for that dictation instead of failing.
- **No missing words in slower apps.** In apps with slow text boxes, words no longer go missing on the screen while you speak. They arrive a moment later instead.
- **Faster Settings pages.** Settings opens its pages faster, with the Text page about 4 times faster.
- **Better recognition for the name Claude.** If you have Claude in your Vocabulary, Murmur now gets it right more often when it sounds like "cloud" (about 80 in 100 instead of 56 in 100 in our test with unusual pronunciations). You can add it in **Settings > Text > Vocabulary**.

## Install in 3 steps

1. Download **Murmur-Setup.exe** below.
2. Double-click it. If Windows says "Windows protected your PC", click **More info**, then **Run anyway**. Your browser may also ask you to **Keep** the file.
3. Follow the setup window: check your microphone and download the offline speech model.

Then click into any text box, press **Ctrl+Space**, speak, press **Ctrl+Space** again, and paste with **Ctrl+V**.

To update, click the Murmur icon and choose **Update Murmur**: it downloads this release, replaces itself and restarts. This needs the GitHub CLI (gh), signed in on your PC with any GitHub account. **Without gh, quit Murmur and run the new Murmur-Setup.exe.** Your settings are kept. Murmur also looks for a new version once a day and tells you once.

Murmur transcribes on your PC with an offline speech model: your voice stays on your computer and no account is needed.

The ZIP contains the same app with a PowerShell installer, for people who prefer it. SHA-256 checksums are attached.
