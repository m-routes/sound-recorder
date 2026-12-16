# Sound Recorder

A tiny app that records whatever sound is playing on your computer. Click **Start Recording**, click **Stop & Save**, and choose where to save the file.

Available for **macOS** and **Windows**. Neither needs anything extra installed to run.

## macOS (`mac/`)

- Needs macOS 14 or later.
- Saves `.m4a` (AAC) files.
- Uses Apple's ScreenCaptureKit to capture system audio; your own Mac's microphone is not recorded.

**Build:**

```bash
cd mac && ./build.sh
```

This creates `Sound Recorder.app` (requires the Xcode Command Line Tools). The first time you click Start, macOS asks for **Screen & System Audio Recording** permission. Allow it in System Settings › Privacy & Security, then reopen the app.

## Windows (`windows/`)

- Works on Windows 10 and 11.
- Saves `.wav` files (16-bit PCM, about 10 MB per minute).
- Uses Windows' built-in WASAPI loopback capture of the default speakers/headphones.

**Build:** double-click `windows\build.bat`. It uses the C# compiler that ships with Windows and creates `SoundRecorder.exe`.

From a Mac or Linux machine with Mono installed you can also build it:

```bash
cd windows && mcs -langversion:5 -target:winexe -optimize+ -out:SoundRecorder.exe -r:System.Windows.Forms.dll -r:System.Drawing.dll SoundRecorder.cs
```

If Windows shows "Windows protected your PC" the first time, click **More info → Run anyway** (the app isn't code-signed).
