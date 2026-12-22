#!/usr/bin/env node
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const args = process.argv.slice(2);
const apply = args.includes('-apply') || args.includes('--apply');
const rootArg = args.find(a => !a.startsWith('-'));
const root = path.resolve(rootArg || process.cwd());
const base = 'd4a086d8ed9331a4b1ffde7ee14524cec765af45';
const files = new Map();
function edit(file, fn) {
  const full = path.join(root, file);
  const raw = fs.readFileSync(full, 'utf8');
  const eol = raw.includes('\r\n') ? '\r\n' : '\n';
  const old = raw.replace(/\r\n/g, '\n');
  const next = fn(old);
  files.set(file, {raw, next: eol === '\r\n' ? next.replace(/\n/g, '\r\n') : next});
}
function replace(s, from, to, label) {
  if (s.includes(to)) return s;
  const first = s.indexOf(from);
  if (first < 0 || s.indexOf(from, first + from.length) >= 0) throw new Error('Missing or ambiguous anchor: ' + label);
  return s.slice(0, first) + to + s.slice(first + from.length);
}
function region(s, start, end, fn, label) {
  const a = s.indexOf(start); const b = s.indexOf(end, a + start.length);
  if (a < 0 || b < 0 || s.indexOf(start, a + start.length) >= 0) throw new Error('Missing or ambiguous region: ' + label);
  return s.slice(0,a) + fn(s.slice(a,b)) + s.slice(b);
}
function insertBefore(s, anchor, addition, marker) {
  if (s.includes(marker)) return s;
  const i = s.indexOf(anchor);
  if (i < 0 || s.indexOf(anchor,i+anchor.length) >= 0) throw new Error('Missing or ambiguous anchor: '+ marker);
  return s.slice(0,i) + addition + s.slice(i);
}
try {
if (!fs.existsSync(path.join(root,'Isuru.VC.slnx'))) throw new Error('Run from Revamp repository root or pass its path.');
edit('src/Isuru.VC.Desktop/Views/SubtitleWorkspaceView.axaml', s => {
  // Move status control out of title textbox cell, preserving bindings.
  if (!s.includes('Search in mpv (no API key)')) {
    s = region(s,'              <TextBlock Classes="h2" Text="2. Find Subtitles" />','              <Grid ColumnDefinitions="*,*" RowDefinitions="Auto,Auto"', part => {
      const m = part.match(/^[ \t]*<ItemsControl ItemsSource="\{Binding ProviderStatuses\}">[\s\S]*?<\/ItemsControl>\n/m);
      if (!m) throw new Error('ProviderStatuses layout anchor missing');
      part = part.replace(m[0], '');
      const end = part.lastIndexOf('</Grid>');
      if (end < 0) throw new Error('Search grid missing');
      const at = end + '</Grid>'.length;
      return part.slice(0,at) + '\n' + m[0] + `              <WrapPanel Orientation="Horizontal" ItemSpacing="8" LineSpacing="4">
                <Button Content="Search in mpv (no API key)" Command="{Binding SearchViaMpvCommand}" IsEnabled="{Binding IsIdle}" />
                <Button Content="Import selected mpv subtitle" Command="{Binding ImportMpvSubtitleCommand}" IsEnabled="{Binding IsIdle}" />
              </WrapPanel>
              <TextBlock Classes="muted" TextWrapping="Wrap" Text="No-key search uses installed/enabled uosc in mpv. Select a video or play one first. After downloading and selecting a subtitle, import it here for sync or merging. Direct title-only search uses configured providers." />` + part.slice(at);
    },'subtitle search layout');
  }
  return s;
});
edit('src/Isuru.VC.Desktop/ViewModels/SubtitleWorkspaceViewModel.cs', s => {
  s = insertBefore(s, '    private async Task<string> DownloadSelectedCoreAsync(CancellationToken token)', `    // No personal API key needed: delegate search to the installed uosc client.
    [RelayCommand]
    private async Task SearchViaMpv()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var player = getPlayer();
            if (!player.UseManagedConfig || !player.EnableUosc || !player.ConfigService.IsUoscInstalledAndActive())
                throw new InvalidOperationException("Install and enable uosc in Tools & Plugins and enable managed mpv configuration first.");
            var selectedVideo = SelectedMediaItem?.VideoPath;
            var media = selectedVideo;
            if (!player.Controller.IsRunning)
            {
                if (string.IsNullOrWhiteSpace(media)) media = player.PlayerInput.Trim();
                if (string.IsNullOrWhiteSpace(media))
                    throw new InvalidOperationException("Select a video or enter a playable URL in Player first.");
                player.PlayerInput = media;
                await player.Play();
            }
            if (!player.Controller.IsRunning)
                throw new InvalidOperationException("mpv did not start. Check Player status and dependency settings.");
            if (!string.IsNullOrWhiteSpace(selectedVideo))
            {
                var active = await player.Controller.GetCurrentMediaPathAsync();
                if (string.IsNullOrWhiteSpace(active) || !File.Exists(active) ||
                    !string.Equals(Path.GetFullPath(selectedVideo), Path.GetFullPath(active), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidOperationException("mpv is playing another video. Stop it or select the currently playing video first.");
            }
            var result = await player.Controller.SendCommandAsync(["script-binding", "uosc/download-subtitles"]);
            if (!result.Success) throw new InvalidOperationException(result.Error);
            WorkspaceStatus = "Opened uosc subtitle search in mpv. Select and download a subtitle there, then click Import selected mpv subtitle. If the menu did not appear, restart mpv after enabling uosc or press Alt+S inside mpv.";
        }
        catch (Exception ex) { WorkspaceStatus = "mpv subtitle search: " + ex.Message; }
        finally { IsBusy = false; setStatus(WorkspaceStatus); log(WorkspaceStatus); }
    }

    [RelayCommand]
    private async Task ImportMpvSubtitle()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var player = getPlayer();
            if (!player.Controller.IsRunning) throw new InvalidOperationException("Start mpv and select a downloaded external subtitle first.");
            var active = await player.Controller.GetCurrentMediaPathAsync();
            if (SelectedMediaItem != null && (string.IsNullOrWhiteSpace(active) || !File.Exists(active) ||
                !string.Equals(Path.GetFullPath(SelectedMediaItem.VideoPath), Path.GetFullPath(active), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw new InvalidOperationException("Selected video does not match the active mpv video. Select the correct video before importing.");
            var tracks = await player.Controller.GetSubtitleTracksAsync();
            var track = tracks.FirstOrDefault(t => t.Selected && t.External && !string.IsNullOrWhiteSpace(t.ExternalFileName));
            var file = track?.ExternalFileName;
            if (string.IsNullOrWhiteSpace(file)) throw new InvalidOperationException("Select a downloaded external subtitle track in mpv first.");
            if (!Path.IsPathRooted(file) && !string.IsNullOrWhiteSpace(active) && File.Exists(active))
                file = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(active))!, file);
            if (!Path.IsPathRooted(file) || !File.Exists(file)) throw new InvalidOperationException("The selected subtitle is not an accessible local file. Download it to disk first.");
            if (!new[] { ".srt", ".ass", ".ssa", ".vtt", ".sub", ".sbv" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException("The selected file is not a supported text subtitle.");
            var full = Path.GetFullPath(file);
            if (SelectedMediaItem == null && !string.IsNullOrWhiteSpace(active) && File.Exists(active)) AddVideos([active]);
            LastDownloadedSubtitlePath = full;
            MergeSubtitlePath = full;
            SyncSubtitlePath = full;
            if (!string.IsNullOrWhiteSpace(track!.Language)) MergeTrackTitle = SubtitleLanguage.FindByCode(track.Language).Name;
            if (SelectedMediaItem != null)
            {
                SelectedMediaItem.MatchedSubtitlePath = full;
                SelectedMediaItem.MatchedSubtitle = Path.GetFileName(full);
                SelectedMediaItem.Language = string.IsNullOrWhiteSpace(track.Language) ? PrimaryLanguage.Code2 : SubtitleLanguage.FindByCode(track.Language).Code2;
                // Require explicit batch approval; imported tracks are available for manual single-file merge.
                SelectedMediaItem.Approved = false;
            }
            WorkspaceStatus = "Imported mpv subtitle: " + Path.GetFileName(full) + ". Ready for sync or manual merge.";
        }
        catch (Exception ex) { WorkspaceStatus = "mpv subtitle import: " + ex.Message; }
        finally { IsBusy = false; setStatus(WorkspaceStatus); log(WorkspaceStatus); }
    }

`, 'private async Task SearchViaMpv()');
  s = replace(s, `                "Online subtitle search requires an API key. " +
                "Open Advanced search & provider credentials.";`, `                "Direct provider search needs a key. For key-free search, select a video and click Search in mpv (no API key).";`, 'missing credential message');
  s = replace(s, `            WorkspaceStatus = $"Found {SearchResults.Count} subtitle result(s).{warnSuffix}";`, `            WorkspaceStatus = $"Found {SearchResults.Count} subtitle result(s).{warnSuffix}" +
                (!openSubtitlesReady && !subDlReady ? " For online results without a key, click Search in mpv (no API key)." : "");`, 'no-key search status');
  return s;
});
edit('src/Isuru.VC.Core/SecretStore.cs', s => {
  s = replace(s,`            TryClearLinuxKeyring("opensubtitles_api_key");
            TryClearLinuxKeyring("subdl_api_key");`, `            TryClearLinuxKeyring("opensubtitles_api_key");
            TryClearLinuxKeyring("opensubtitles_user");
            TryClearLinuxKeyring("opensubtitles_pass");
            TryClearLinuxKeyring("subdl_api_key");`, 'clear all keyring fields');
  s = replace(s,`            var stdout = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(2000)) { Tools.Kill(p); return null; }
            return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;`, `            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                Task.WhenAll(p.WaitForExitAsync(timeout.Token), stdoutTask, stderrTask).WaitAsync(timeout.Token).GetAwaiter().GetResult();
                var stdout = stdoutTask.GetAwaiter().GetResult();
                return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
            }
            catch (OperationCanceledException) { Tools.Kill(p); return null; }`, 'bounded keyring lookup');
  s = replace(s,`            p.StandardInput.Write(value);
            p.StandardInput.Close();
            if (!p.WaitForExit(2500)) { Tools.Kill(p); return false; }
            return p.ExitCode == 0;`, `            var stdoutTask = p.StandardOutput.ReadToEndAsync();
            var stderrTask = p.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            try
            {
                p.StandardInput.WriteAsync(value.AsMemory(), timeout.Token).GetAwaiter().GetResult();
                p.StandardInput.Close();
                Task.WhenAll(p.WaitForExitAsync(timeout.Token), stdoutTask, stderrTask).WaitAsync(timeout.Token).GetAwaiter().GetResult();
                return p.ExitCode == 0;
            }
            catch (OperationCanceledException) { Tools.Kill(p); return false; }`, 'bounded keyring store');
  return s;
});
edit('src/Isuru.VC.Core/Subtitles/SubDlProvider.cs', s => region(s, '    public async Task<(byte[] Content, string FileName)> DownloadAsync(', '    public async Task<(bool Valid, string Message)> ValidateConfigurationAsync(', part => {
  part = replace(part, `        var apiKey = getApiKey()?.Trim();\n`, `        // Anonymous downloads do not require forwarding the search API key.\n`, 'download credential isolation');
  part = replace(part, `        if (!Tools.IsWebUrl(url))\n            throw new InvalidOperationException("Invalid SubDL download URL.");`, `        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.Host.Equals("dl.subdl.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Untrusted SubDL download URL.");`, 'SubDL download host');
  part = replace(part, `        if (!string.IsNullOrWhiteSpace(apiKey)) req.Headers.Add("X-API-Key", apiKey);\n`, `        // Never attach credentials to a returned download URL.\n`, 'remove download header');
  part = replace(part, `        using var resp = await http.SendAsync(req, token);\n        EnsureSuccess(resp, "SubDL download");\n\n        var bytes = await resp.Content.ReadAsByteArrayAsync(token);\n        if (bytes.Length > 15 * 1024 * 1024)\n            throw new InvalidOperationException("SubDL archive exceeded safety size limit (15 MB).");`, `        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        EnsureSuccess(resp, "SubDL download");
        const int max = 15 * 1024 * 1024;
        if (resp.Content.Headers.ContentLength is long length && length > max)
            throw new InvalidOperationException("SubDL archive exceeded safety size limit (15 MB).");
        await using var stream = await resp.Content.ReadAsStreamAsync(deadline.Token);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), deadline.Token)) > 0)
        {
            if (buffer.Length + read > max) throw new InvalidOperationException("SubDL archive exceeded safety size limit (15 MB).");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();`, 'bounded SubDL download');
  return part;
},'SubDL download method'));
edit('src/Isuru.VC.Core/Ffmpeg/FfmpegUpdateService.cs', s => {
  s = replace(s,`(mode is FfmpegUpdateMode.SmartCompatible or FfmpegUpdateMode.MaximumHardwareSupport or FfmpegUpdateMode.LegacyCompatibility))`, `(mode == FfmpegUpdateMode.SmartCompatible))`, 'early stop only smart mode');
  s = replace(s,`                    report = res.CandidateValidation ?? new FfmpegValidationReport(
                        false, null, false, false, false, false, false, false, false, false, false, false, false, false, false, false,
                        [], [], [res.Message], [], DateTimeOffset.UtcNow);
                    valCache.Save(target, profile, report);`, `                    if (token.IsCancellationRequested) { cancelled = true; break; }
                    report = res.CandidateValidation;
                    if (report != null) valCache.Save(target, profile, report);
                    else onStage?.Invoke(FfmpegOperationStage.Failed, res.Message);`, 'auto-search transient failures');
  s = replace(s,`                report = new FfmpegValidationReport(
                    false, null, false, false, false, false, false, false, false, false, false, false, false, false, false, false,
                    [], [], [ex.Message], [], DateTimeOffset.UtcNow);
                valCache.Save(target, profile, report);`, `                // Transport/process errors without a real test result are retryable.
                onStage?.Invoke(FfmpegOperationStage.Failed, ex.Message);`, 'auto-search exception not cached');
  s = replace(s,`        var winner = FfmpegCompatibilityService.GetRecommendedCandidate(finalRanked);`, `        var winner = FfmpegCompatibilityService.GetRecommendedCandidate(finalRanked.Where(c => c.ValidationResult is { Passed: true }));`, 'verified-only auto-search winner');
  s = replace(s,`                    .FirstOrDefault(m => m.BuildId != uniqueBuildId && m.BuildId != manifest.PreviousBuildId);`, `                    .FirstOrDefault(m => !m.IsCustom && m.BuildId != uniqueBuildId && m.BuildId != manifest.PreviousBuildId);`, 'protect custom imported installations');
  return s;
});
edit('src/Isuru.VC.Desktop/ViewModels/FfmpegCompatibilityViewModel.cs', s => {
  // A failed download/cancel is not a runtime test result. Keep retry available.
  const old = `            else if (!res.Success)\n            {\n                var syntheticFail = new FfmpegValidationReport(\n                    false, null, false, false, false, false, false, false, false, false, false, false, false, false, false, false,\n                    [], [], [res.Message], [], DateTimeOffset.UtcNow);\n                PersistValidationIntoCandidates(target, syntheticFail);\n            }`;
  s = replace(s,old,`            // Operational errors without a real validation report must not poison the compatibility cache.`, 'temporary failures not cached');
  s = replace(s,`            lastRawCandidates = result.RankedCandidates;
            ApplyModeRanking(lastRawCandidates, LatestProfile, SelectedUpdateMode);`, `            lastRawCandidates = result.RankedCandidates;
            ApplyModeRanking(lastRawCandidates, LatestProfile, SelectedUpdateMode);
            RecommendedCandidate = result.RecommendedCandidate;
            SelectedCandidate = result.RecommendedCandidate;
            RecommendedCandidateSummary = result.Summary;`, 'respect verified auto-search result in UI');
  return s;
});
edit('tests/Isuru.VC.Checks/Stage18CompatibilityEngineTests.cs', s => {
  if (!s.includes('// APT adapter integration is Linux-only; parser and snapshots run everywhere.')) {
    s = region(s, '            bool realAptExecuted = false;', '            var snap1 = new ManagedDependencyInstaller.FfmpegProtectionSnapshot', part => {
      return '            // APT adapter integration is Linux-only; parser and snapshots run everywhere.\n            if (OperatingSystem.IsLinux())\n            {\n' + part.trimEnd().split('\n').map(l => '    '+l).join('\n') + '\n            }\n            else\n            {\n                Console.WriteLine("SKIP: Stage18-17b APT integration requires Linux.");\n            }\n\n';
    }, 'APT-specific CI test');
  }
  return s;
});
const changes = [...files].filter(([,f]) => f.raw !== f.next);
console.log('Target baseline: '+base+'\nRepository: '+root);
for (const [name] of changes) console.log('CHANGE '+name);
if (!changes.length) { console.log('No changes needed.'); process.exit(0); }
if (!apply) { console.log('Preview only. Re-run with -apply to write files.'); process.exit(0); }
const backup = path.join(root,'.isuru-vc-fix-backups',new Date().toISOString().replace(/[:.]/g,'-')+'-'+crypto.randomBytes(3).toString('hex'));
for (const [name,f] of changes) { const dest=path.join(backup,name); fs.mkdirSync(path.dirname(dest),{recursive:true}); fs.writeFileSync(dest,f.raw); }
const written=[];
try {
  for (const [name,f] of changes) { const dest=path.join(root,name); const tmp=dest+'.patch-'+crypto.randomBytes(4).toString('hex'); try { fs.writeFileSync(tmp,f.next); fs.renameSync(tmp,dest); written.push(name); } finally { if(fs.existsSync(tmp))fs.unlinkSync(tmp); } }
} catch (err) { for(const name of written) fs.writeFileSync(path.join(root,name),files.get(name).raw); throw err; }
console.log('Applied '+changes.length+' files. Backup: '+backup+'\nRun git diff and dotnet build before committing. No GitHub changes made.');
} catch (e) { console.error('Patch aborted: '+e.message+'\nNo changes were applied if anchor validation failed.'); process.exitCode=1; }
