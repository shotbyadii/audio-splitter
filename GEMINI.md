# Gemini / Antigravity Standing Directives — AudioSplitter

1. **Read `PROJECT.md` first:** Do not scan all `.cs`/`.xaml` files at the start of a conversation. Use `PROJECT.md` to jump directly to the relevant file.
2. **Build & Launch:**
   - Build with `& "$env:LocalAppData\Microsoft\dotnet\dotnet.exe" build "AudioSplitter\AudioSplitter.csproj" -c Release`.
   - When relaunching the app, kill any running `AudioSplitter.exe` process first, then launch `AudioSplitter\bin\Release\net8.0-windows\AudioSplitter.exe`.
3. **Config & Git Hygiene:**
   - Never commit or bundle `router-config.json` (gitignored personal device/preset config).
   - `AudioSplitter/.git/config` has local author `shotbyadii <krshnaditya2@gmail.com>` — keep commits under that identity.
   - For GitHub releases, build from a detached `git worktree` of the release tag before zipping.
4. **UI & Theme Invariants:**
   - Preserve both `Slate` and `Amber Console` themes in `ThemeManager.cs` and `MainWindow.xaml`.
   - `Amber Console` uses sharp/pixel-stepped aesthetics (no rounded corners) and interactive background pixel-grid glow.
   - Keep `Viewbox` aspect-locked dynamic scaling intact without clipping bottom controls.
5. **Keep Docs Current:**
   - Whenever you add, remove, rename, or significantly repurpose a file or command, update `PROJECT.md` in the same task.
