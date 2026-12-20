# Tray app acceptance checks (user-run)

Windows checks come first. The [macOS checks](#macos) follow the same steps with Mac controls.

## Windows

Build first: `node scripts/build.mjs build`. Close any running `Murmur.Probe.exe`. Then run
`build\Murmur.exe`. It should briefly show a shortcut hint pill and a black waveform
icon in the tray (^ hidden icons). Reopening should reveal status without a second
engine. A startup failure should show an actionable dialog with a details-file path.

1. **Startup**: hover the tray icon after about 10 s. The tooltip should say *Murmur — Ready*.
2. **Short take**: click into Notepad, press Ctrl+Space. Dots appear, then the live waveform
   (the bars should move with your voice). Say a sentence. Press Ctrl+Space again. The
   shimmer shows, then *Copied*. Ctrl+V in Notepad pastes the sentence. Notepad keeps focus
   throughout.
3. **Second take straight after**: same again. The text must be only the new sentence
   (no leftovers from take 1).
4. **Cancel**: Ctrl+Space, speak, press Esc. The pill disappears and the clipboard is unchanged.
5. **Early second press**: set the engine to *Start on demand*, press Ctrl+Space and then press it
   again while the dots still show. The pill disappears and nothing is copied. With the engine
   already ready, an early second press finalizes whatever was heard. A silent take shows
   *No speech detected*, and no words are lost if you started talking early.
6. **No speech**: Ctrl+Space, stay silent 3 s, Ctrl+Space. You should see *No speech detected*.
7. **Recent**: tray menu → Recent lists the takes; clicking one copies it again.
8. **Long take**: 2–7 minutes; opening and closing sentences both present.
9. **Options**: switch the overlay to top, toggle auto-paste, and change the shortcut. Each takes
   effect immediately and survives a restart.
10. **Resources**: Task Manager while idle. Murmur.exe should be ~0% CPU. Note its memory and
    the claude.exe child's memory.
11. **Quit**: tray → Quit. Murmur.exe and its claude.exe child both disappear.

Report anything odd with the last lines of `build\data\app\murmur.log` (tray → Open logs folder).

12. **Silence**: starting, stopping, copying, errors, tray notifications and reopening
    Murmur should provide visual feedback without playing a sound.
13. **Tray menu**: click into Notepad, then tray → Start dictation. Notepad comes back to the front and
    gets the text (with auto paste on). Tray → Paste last dictation pastes it there again. The menu names
    your microphone. With the desktop in front, Paste last dictation only copies and says so.
14. **Edit while dictating**: Settings → Engine → Live preview → Type live into the app. Dictate into
    Notepad, change a word in the middle with the keyboard, leave the cursor there and keep talking. The
    cursor goes back to the end, the edit stays and nothing appears twice.
15. **Voice commands**: on a new install, "new line" is typed as words. After turning voice commands on in
    Settings → Text it starts a new line.
16. **Pill alerts**: mute the microphone in Windows and dictate. The pill says so, and Settings → General
    lists it under Recent problems.
17. **Update** (with an older build, 0.3.1 or so, and `gh` signed in): tray → Update Murmur. Murmur
    restarts as the new version with the same settings.

For 18 to 21, set Live preview to *Type live into the app* and install the speech detector first: Settings → Models →
Download… → *Silero VAD v6.2*. Use Notepad, then a text box in the browser.

18. **Pause in mid-sentence**: say "I went to the", wait 5 s, go on with "old harbour with my friend". No full stop and
    no "..." appears in the pause. The sentence goes on in lower case and no word is missing or there twice.
19. **Pause after a sentence**: say a whole sentence, wait 5 s, say another one. The full stop is missing during the pause
    and comes together with the first word of the next sentence. Stop after that one: its full stop is typed at the end.
20. **Pause and a click**: say a sentence, pause, click somewhere in the middle of it, keep talking. The cursor goes
    back to the end, and the full stop and the new sentence are typed there, not at the click.
21. **Pause and a line break further up**: say two sentences, pause, press Enter between them, put the cursor back at the
    end and keep talking. The line break stays, and the full stop comes with the next word. Then pause, press Enter at
    the very end and keep talking: the new line begins without a full stop.

## macOS

Run the offline suite with `node scripts/build.mjs test`, then build and install from the repository root
with `macos/scripts/install.sh` (builds, copies to `~/Applications/Murmur.app` and launches it). Quit any older
Murmur first. The app has no Dock icon; look for the black waveform in the menu bar.

0. **Permissions and sign-in**: on a brand-new install, a Terminal sign-in window opens by itself once, and
   the Murmur menu lists *Finish setting up Murmur* with ⚠️ items until each is done. Allow Microphone when asked. In *System Settings › Privacy & Security ›
   Accessibility*, turn on Murmur (Fn hold and auto paste need it). Within about 2 s the pill should say
   *Hold Fn to dictate*. Set *Keyboard › "Press 🌐 key to"* to *Do Nothing*. Then **Account → Sign in to
   Claude…** in the Murmur menu: a Terminal window opens Claude with Murmur's own profile. There should be
   no theme or folder-trust question. Sign in, type `/exit`. Your normal `claude` login must be unchanged
   (`claude` in a new Terminal still shows your own account).
1. **Startup**: the menu's status line should read *Ready* after about 10 s.
2. **Short take**: click into TextEdit, hold Fn. Dots appear, then the live waveform (the bars should
   move with your voice). Say a sentence, release Fn. The shimmer shows, then *Copied*. ⌘V in TextEdit
   pastes the sentence. TextEdit keeps focus and the text cursor throughout. A quick Fn tap (< 0.3 s)
   does nothing.
3. **Second take straight after**: same again. The text must be only the new sentence.
4. **Cancel**: hold Fn, speak, press Esc while still holding. The pill disappears and the clipboard is
   unchanged.
5. **Early release**: set the engine to *Start on demand*, hold Fn and release while the dots still show.
   The pill disappears and nothing is copied.
6. **No speech**: hold Fn, stay silent 3 s, release. You should see *No speech detected*.
7. **Recent**: menu → Recent lists the takes; clicking one copies it again.
8. **Long take**: 2–7 minutes; opening and closing sentences both present. Past roughly 1,500
   characters Claude scrolls the prompt ("↑ N more"); the take must still finish and copy everything.
9. **Options**: switch the overlay to top, toggle auto paste, and switch the shortcut to ⌥ Space and back.
   With ⌥ Space, press to start and press again to finish. Each takes effect immediately and survives a
   quit and relaunch. With auto paste on, the text arrives in TextEdit without ⌘V and without a Return.
10. **Resources**: Activity Monitor while idle. Murmur should be ~0% CPU. Note its memory and the
    `claude` child's memory.
11. **Quit**: menu → Quit Murmur. Murmur and its `claude` child both disappear
    (`pgrep -fl "Application Support/Murmur"` prints nothing).
12. **Silence**: starting, stopping, copying and errors give visual feedback without any sound.
13. **Privacy**: `grep` the log for a distinctive word you dictated; it must not appear.

Report anything odd with the last lines of `~/Library/Application Support/Murmur/app/murmur.log`
(menu → Open logs folder).
