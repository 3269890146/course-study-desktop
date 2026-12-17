/*
 * 文件说明：CoursePlayer.cs
 * 职责角色：本文件实现学习通课程的连续播放、暂停/继续、当前章节识别、平台任务点完成状态核对、
 *           同页多视频串行排队、同章节多页签（Tab）完整遍历以及自动切换下一节。
 *           核心原则：
 *           1. 两阶段控制：先「只读全景扫描」收集主文档、同源子框架与跨子域 CoreWebView2Frame 中的全部视频与任务点容器，
 *              再按页面顺序严格「串行」控制唯一目标视频播放，绝不让多视频同时播放或只播第一个就切章；
 *           2. 逐个任务点独立核对：每个视频必须核对自身所属任务点容器（.ans-attach-ct）的完成状态，
 *              只有当本页所有视频任务点全部完成后，才允许切换同章下一页签或下一小节；
 *           3. 遇到登录过期、身份核验/验证码弹窗、或视频播完但长时间未出现平台完成标记时，立即停在原页并在状态栏显示明确原因。
 */
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace XuexitongDesktop
{
    /// <summary>
    /// 单个扫描到的视频元素及其所属任务点容器状态。
    /// </summary>
    internal sealed class ScannedVideoInfo
    {
        public string Vid { get; set; }
        public int FrameIndex { get; set; } // -1 表示主文档/同源子文档；>=0 表示 WebViewFrameRegistry 中的跨子域 frame 索引
        public bool HasJobMarker { get; set; }
        public bool JobFinished { get; set; }
        public bool CannotAccelerate { get; set; }
        public bool IsPaused { get; set; }
        public bool IsEnded { get; set; }
        public double CurrentTime { get; set; }
        public double Duration { get; set; }
        public int ReadyState { get; set; }
        public double PlaybackRate { get; set; }
        public bool ImmediatePlayed { get; set; }

        public ScannedVideoInfo()
        {
            Vid = "";
        }
    }

    /// <summary>
    /// 单个章节页签（Tab）描述信息。
    /// </summary>
    internal sealed class ScannedTabInfo
    {
        public int Index { get; set; }
        public string Id { get; set; }
        public string Title { get; set; }
        public bool IsActive { get; set; }
        public bool IsQuizTab { get; set; }
        public bool IsVideoTab { get; set; }
        public bool IsDiscussionTab { get; set; }

        public ScannedTabInfo()
        {
            Id = "";
            Title = "";
        }
    }

    /// <summary>
    /// 单次巡检课程页面的返回状态快照。
    /// </summary>
    internal sealed class CourseStepSnapshot
    {
        public bool IsChaoxingPage { get; set; }
        public bool GuardBlocked { get; set; }
        public string GuardReason { get; set; }
        public string ChapterTitle { get; set; }
        public string StepTabTitle { get; set; }
        public bool SwitchedToVideoTab { get; set; }
        public int VideoCount { get; set; }
        public int TotalVideoJobs { get; set; }
        public int FinishedVideoJobs { get; set; }
        public int CurrentVideoIndex { get; set; }
        public bool IsPaused { get; set; }
        public bool IsEnded { get; set; }
        public double CurrentTime { get; set; }
        public double Duration { get; set; }
        public bool JobFinished { get; set; }
        public bool SwitchedNextChapter { get; set; }
        public string NextChapterTitle { get; set; }
        public bool CourseAllCompleted { get; set; }
        public string StatusMessage { get; set; }

        public CourseStepSnapshot()
        {
            GuardReason = "";
            ChapterTitle = "";
            StepTabTitle = "";
            NextChapterTitle = "";
            StatusMessage = "";
        }
    }

    /// <summary>
    /// 课程连续播放与自动切章控制器。
    /// </summary>
    internal sealed class CoursePlayer
    {
        private readonly WebView2 browser;
        private readonly ToolStripStatusLabel statusLabel;
        private readonly ToolStripLabel chapterLabel;
        private readonly Timer monitorTimer;
        private readonly System.Threading.SemaphoreSlim playbackGate = new System.Threading.SemaphoreSlim(1);
        private bool isRunning;
        private bool disposed;
        private int playbackVersion;
        private int endedWithoutJobFinishTicks;
        private string readingProbeKey;
        private WebView2 videoPreview;
        private Uri previewChapter;
        private Uri previewMedia;
        private string lastReadingAdvanceKey;

        // 切章/切页签防抖与卡顿自愈状态
        private DateTime lastAdvanceUtc = DateTime.MinValue;
        private string lastAdvanceContextKey;
        private string lastChapterScopeKey;
        private readonly HashSet<string> visitedTabKeys = new HashSet<string>(StringComparer.Ordinal);
        private string lastTargetVid;
        private double lastTargetTime;
        private int stalledTicks;
        private int activeTargetFrameIndex = -2;
        private string activeTargetVid = "";
        private bool advancedFromCompletedVideoTabInChapter;

        private const int MaxWaitJobFinishTicks = 4;
        private const int MaxWaitPageVideoFinishTicks = 15;
        private const int MaxStalledTicks = 8;

        private double targetPlaybackRate = 2.0;
        internal double TargetPlaybackRate
        {
            get { return targetPlaybackRate; }
            set
            {
                if (value <= 0) value = 1.0;
                targetPlaybackRate = value;
            }
        }

        internal bool PauseOnQuizTab { get; set; }

        internal bool IsRunning
        {
            get { return isRunning; }
        }

        internal CoursePlayer(WebView2 browser, ToolStripStatusLabel statusLabel, ToolStripLabel chapterLabel)
        {
            this.browser = browser;
            this.statusLabel = statusLabel;
            this.chapterLabel = chapterLabel;
            this.monitorTimer = new Timer { Interval = 1200 };
            this.monitorTimer.Tick += async delegate { await OnMonitorTickAsync(); };
            browser.Disposed += delegate
            {
                disposed = true;
                isRunning = false;
                playbackVersion++;
                monitorTimer.Dispose();
            };
        }

        /// <summary>
        /// 启动或继续连续播放模式。
        /// </summary>
        internal async Task StartOrResumeAsync()
        {
            if (disposed) return;
            playbackVersion++;
            isRunning = true;
            endedWithoutJobFinishTicks = 0;
            stalledTicks = 0;
            lastTargetVid = null;
            readingProbeKey = null;
            lastReadingAdvanceKey = null;
            lastAdvanceUtc = DateTime.MinValue;
            lastAdvanceContextKey = null;
            visitedTabKeys.Clear();
            advancedFromCompletedVideoTabInChapter = false;
            monitorTimer.Start();
            await StepOnceAsync(true);
        }

        /// <summary>
        /// 暂停连续播放，并向当前页面全部视频发送暂停指令。
        /// </summary>
        internal async Task PauseAsync()
        {
            if (disposed) return;
            int version = ++playbackVersion;
            isRunning = false;
            monitorTimer.Stop();
            if (statusLabel != null) statusLabel.Text = "正在暂停视频……";
            // 等当前巡检退出，再暂停播放器，避免上一轮播放指令晚到。
            await playbackGate.WaitAsync();
            try
            {
                if (version != playbackVersion || disposed) return;
                if (!IsValidChaoxingUrl(browser))
                {
                    UpdateUi("", "请先打开学习通课程页面。");
                    return;
                }
                var preview = GetCurrentVideoPreview();
                var result = preview == null
                    ? await PauseVideosInPageAsync(browser)
                    : await PauseVideosInPageAsync(preview, GuardPreviewScript);
                if (version != playbackVersion || disposed) return;
                UpdateUi(result.Item1, result.Item2
                    ? "已暂停播放（点击「连续播放」可继续）。"
                    : "连续播放已停止，未能确认网页视频已暂停。请检查播放器。");
            }
            catch (Exception ex)
            {
                if (version == playbackVersion && !disposed) UpdateUi("", "暂停视频失败：" + ex.Message);
            }
            finally { playbackGate.Release(); }
        }

        // 只接管学习通播放器打开的已知 MP4 预览，避免把普通外链当作课程视频。
        internal static bool IsVideoPreviewRequest(string frameSource, string destination)
        {
            Uri frame;
            Uri media;
            return Uri.TryCreate(frameSource, UriKind.Absolute, out frame) &&
                frame.Scheme == Uri.UriSchemeHttps &&
                frame.Host.EndsWith(".chaoxing.com", StringComparison.OrdinalIgnoreCase) &&
                frame.AbsolutePath == "/ananas/modules/video/index-video-pc.html" &&
                Uri.TryCreate(destination, UriKind.Absolute, out media) &&
                media.Scheme == Uri.UriSchemeHttps &&
                media.Host.Equals("s2.cldisk.com", StringComparison.OrdinalIgnoreCase) &&
                media.AbsolutePath.StartsWith("/sv-w2/video/", StringComparison.Ordinal) &&
                media.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase);
        }

        internal void TrackVideoPreview(WebView2 preview, Uri chapter, Uri media)
        {
            videoPreview = preview;
            previewChapter = chapter;
            previewMedia = media;
        }

        private WebView2 GetCurrentVideoPreview()
        {
            if (videoPreview == null || videoPreview.IsDisposed || !Equals(previewChapter, browser.Source))
                return null;
            return videoPreview;
        }

        // 执行前再次核对地址，以免预览窗口在巡检期间导航到其他网页。
        private string GuardPreviewScript(string script)
        {
            string address = new JavaScriptSerializer().Serialize(previewMedia.AbsoluteUri);
            return "(function(){return location.href === " + address + " ? (" + script + ") : null;})()";
        }

        private async Task OnMonitorTickAsync()
        {
            if (disposed || !isRunning || playbackGate.CurrentCount == 0) return;
            await StepOnceAsync(true);
        }

        /// <summary>
        /// 执行单步巡检与控制：两阶段扫描、核对任务点完成状态、串行播放并自动切页签/切章。
        /// </summary>
        internal async Task<CourseStepSnapshot> StepOnceAsync(bool autoPlayAndAdvance)
        {
            int version = playbackVersion;
            await playbackGate.WaitAsync();
            try
            {
                if (version != playbackVersion || disposed) return new CourseStepSnapshot();
                return await InspectAndPlayAsync(autoPlayAndAdvance, version);
            }
            finally { playbackGate.Release(); }
        }

        private async Task<CourseStepSnapshot> InspectAndPlayAsync(bool autoPlayAndAdvance, int version)
        {
            var snap = new CourseStepSnapshot();
            if (!IsValidChaoxingUrl(browser))
            {
                snap.IsChaoxingPage = false;
                snap.StatusMessage = "请先打开学习通课程页面。";
                UpdateUi("", snap.StatusMessage);
                return snap;
            }
            snap.IsChaoxingPage = true;

            try
            {
                var serializer = new JavaScriptSerializer();
                bool canOpenPreview = autoPlayAndAdvance && GetCurrentVideoPreview() == null;
                string topScanScript = BuildScanScript(canOpenPreview, autoPlayAndAdvance, autoPlayAndAdvance, targetPlaybackRate);
                string frameScanScript = BuildScanScript(false, autoPlayAndAdvance, false, targetPlaybackRate);
                string rawJson = await browser.ExecuteScriptAsync(topScanScript);
                if (version != playbackVersion || disposed) return snap;

                string json = serializer.Deserialize<string>(rawJson);
                var data = serializer.Deserialize<Dictionary<string, object>>(json);

                bool canAdvanceReading = GetBool(data, "canAdvanceReading");
                bool hasVideoOrQuiz = GetBool(data, "hasVideoOrQuiz");
                bool hasVideoPreview = GetBool(data, "hasVideoPreview");
                bool chapterFinished = GetBool(data, "chapterFinished");
                bool topJobFinished = GetBool(data, "jobFinished");
                bool hasQuizContent = GetBool(data, "hasQuizContent");
                bool hasPendingVideoElement = GetBool(data, "hasPendingVideoElement");
                bool isQuizOrDiscussionPage = GetBool(data, "isQuizOrDiscussionPage");

                snap.GuardBlocked = GetBool(data, "guardBlocked");
                snap.GuardReason = GetString(data, "guardReason");
                snap.ChapterTitle = GetString(data, "chapterTitle");
                snap.StepTabTitle = GetString(data, "stepTabTitle");

                int totalVideoJobs = GetInt(data, "totalVideoJobs");
                int finishedVideoJobs = GetInt(data, "finishedVideoJobs");
                bool anyPageNoAccelHint = GetBool(data, "pageHasNoAccelHint");

                var allVideos = new List<ScannedVideoInfo>();
                var seenVids = new HashSet<string>(StringComparer.Ordinal);
                AppendVideosFromDict(data, -1, allVideos, seenVids);

                var tabs = ParseTabsFromDict(data);

                // 同时只读扫描所有子 CoreWebView2Frame（兼容跨子域 iframe 嵌套的课程卡片与视频播放器）
                var frames = WebViewFrameRegistry.GetAliveFrames(browser);
                for (int i = 0; i < frames.Count; i++)
                {
                    var frame = frames[i];
                    try
                    {
                        string fRaw = await WebViewFrameRegistry.ExecuteCourseFrameScriptAsync(frame, frameScanScript);
                        if (version != playbackVersion || disposed) return snap;
                        string fJson = serializer.Deserialize<string>(fRaw);
                        if (String.IsNullOrEmpty(fJson)) continue;
                        var fData = serializer.Deserialize<Dictionary<string, object>>(fJson);
                        if (fData == null) continue;

                        hasVideoOrQuiz |= GetBool(fData, "hasVideoOrQuiz");
                        hasVideoPreview |= GetBool(fData, "hasVideoPreview");
                        hasQuizContent |= GetBool(fData, "hasQuizContent");
                        hasPendingVideoElement |= GetBool(fData, "hasPendingVideoElement");
                        isQuizOrDiscussionPage |= GetBool(fData, "isQuizOrDiscussionPage");
                        topJobFinished |= GetBool(fData, "jobFinished");
                        anyPageNoAccelHint |= GetBool(fData, "pageHasNoAccelHint");
                        totalVideoJobs += GetInt(fData, "totalVideoJobs");
                        finishedVideoJobs += GetInt(fData, "finishedVideoJobs");

                        if (GetBool(fData, "guardBlocked") && !snap.GuardBlocked)
                        {
                            snap.GuardBlocked = true;
                            snap.GuardReason = GetString(fData, "guardReason");
                        }

                        AppendVideosFromDict(fData, i, allVideos, seenVids);
                    }
                    catch (Exception)
                    {
                    }
                }
                if (version != playbackVersion || disposed) return snap;

                // 若跨子域页面某处声明了不可加速提示，而视频位于独立 iframe 未匹配到自身 .ans-attach-ct，则兜底启用 1x 防风控
                if (anyPageNoAccelHint)
                {
                    for (int vi = 0; vi < allVideos.Count; vi++)
                    {
                        if (!allVideos[vi].HasJobMarker)
                        {
                            allVideos[vi].CannotAccelerate = true;
                        }
                    }
                }

                // 当章节切换时重置本节已访问页签记录
                string chapterScopeKey = (browser.Source != null ? browser.Source.AbsoluteUri : "") + "\n" + snap.ChapterTitle;
                if (!String.Equals(lastChapterScopeKey, chapterScopeKey, StringComparison.Ordinal))
                {
                    lastChapterScopeKey = chapterScopeKey;
                    visitedTabKeys.Clear();
                    advancedFromCompletedVideoTabInChapter = false;
                    endedWithoutJobFinishTicks = 0;
                    stalledTicks = 0;
                    lastTargetVid = null;
                    activeTargetFrameIndex = -2;
                    activeTargetVid = "";
                }

                // 切章/切页签刚触发的短暂加载保护（只保护实际发生点击后的 1.8 秒，防止连跳）
                string currentContextKey = chapterScopeKey + "\n" + snap.StepTabTitle;
                if (!String.IsNullOrEmpty(lastAdvanceContextKey))
                {
                    if (!String.Equals(currentContextKey, lastAdvanceContextKey, StringComparison.Ordinal))
                    {
                        // 已经成功切换到新页面/新页签，解除防抖
                        lastAdvanceContextKey = null;
                        lastAdvanceUtc = DateTime.MinValue;
                    }
                    else if ((DateTime.UtcNow - lastAdvanceUtc).TotalMilliseconds < 1800)
                    {
                        snap.StatusMessage = "正在等待页面切换加载……";
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }
                    else
                    {
                        lastAdvanceContextKey = null;
                    }
                }

                snap.VideoCount = allVideos.Count;
                snap.TotalVideoJobs = totalVideoJobs;
                snap.FinishedVideoJobs = finishedVideoJobs;

                // 标记当前激活页签已访问
                MarkActiveTabVisited(tabs, snap.StepTabTitle);

                // 1. 若检测到登录过期或身份核验/验证码弹窗，立即停在原页并显示原因
                if (snap.GuardBlocked)
                {
                    readingProbeKey = null;
                    isRunning = false;
                    monitorTimer.Stop();
                    snap.StatusMessage = "已停在原页：" + snap.GuardReason;
                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                    return snap;
                }

                // 2. 附件播放器位于独立窗口。播完后只参考原课程当前章节的完成标记。
                var preview = GetCurrentVideoPreview();
                if (hasVideoPreview && preview != null && Equals(preview.Source, previewMedia))
                {
                    string previewRaw = await preview.ExecuteScriptAsync(GuardPreviewScript(BuildScanScript(false, autoPlayAndAdvance, false, targetPlaybackRate)));
                    if (version != playbackVersion || disposed || GetCurrentVideoPreview() != preview) return snap;
                    string previewJson = serializer.Deserialize<string>(previewRaw);
                    if (!String.IsNullOrEmpty(previewJson))
                    {
                        var previewData = serializer.Deserialize<Dictionary<string, object>>(previewJson);
                        var previewVideos = new List<ScannedVideoInfo>();
                        AppendVideosFromDict(previewData, -1, previewVideos, new HashSet<string>(StringComparer.Ordinal));
                        if (previewVideos.Count > 0)
                        {
                            ScannedVideoInfo pv = previewVideos[0];
                            pv.JobFinished = chapterFinished;
                            allVideos.Clear();
                            allVideos.Add(pv);
                            snap.VideoCount = 1;
                            snap.IsPaused = pv.IsPaused;
                            snap.IsEnded = pv.IsEnded;
                            snap.CurrentTime = pv.CurrentTime;
                            snap.Duration = pv.Duration;
                            snap.JobFinished = chapterFinished;

                            bool previewEnded = pv.IsEnded || (pv.Duration > 0.5 && pv.CurrentTime >= pv.Duration - 0.15);
                            if (autoPlayAndAdvance && !previewEnded)
                            {
                                double rate = pv.CannotAccelerate ? 1.0 : targetPlaybackRate;
                                await preview.ExecuteScriptAsync(GuardPreviewScript(BuildPlayVideoScript(pv.Vid, rate)));
                                if (version != playbackVersion || disposed || GetCurrentVideoPreview() != preview) return snap;
                            }
                        }
                    }
                }
                if (snap.VideoCount == 0 && hasVideoPreview)
                {
                    readingProbeKey = null;
                    snap.StatusMessage = preview != null
                        ? "正在等待视频附件加载……"
                        : "检测到视频附件。若预览窗口未打开，请点击橙色播放入口。";
                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                    return snap;
                }

                // 3. 当前页签未发现 <video> 时的处理（先检查显式视频页签，再检查是否存在懒加载视频容器，最后处理纯教材页）
                if (snap.VideoCount == 0)
                {
                    // 3.1 检查是否还有未访问且包含“视频”字样的页签，优先切换过去
                    if (autoPlayAndAdvance)
                    {
                        ScannedTabInfo nextVideoTab = FindNextVideoTab(tabs);
                        if (nextVideoTab != null)
                        {
                            readingProbeKey = null;
                            bool clicked = await ClickTabByInfoAsync(browser, nextVideoTab);
                            if (version != playbackVersion || disposed) return snap;
                            if (clicked)
                            {
                                MarkTabVisited(nextVideoTab);
                                lastAdvanceUtc = DateTime.UtcNow;
                                lastAdvanceContextKey = currentContextKey;
                                snap.SwitchedToVideoTab = true;
                                snap.StatusMessage = "已自动切换到「" + nextVideoTab.Title + "」页签，正在等待视频加载……";
                                UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                                return snap;
                            }
                        }
                    }

                    // 3.2 如果页面存在未完成的视频任务点容器或正在加载的视频 iframe，停留等待而非跳走
                    int unfinishedJobs = Math.Max(0, totalVideoJobs - finishedVideoJobs);
                    if (unfinishedJobs > 0 || hasPendingVideoElement)
                    {
                        readingProbeKey = null;
                        snap.StatusMessage = unfinishedJobs > 0
                            ? String.Format("检测到 {0} 个未完成视频任务点正在加载中……", unfinishedJobs)
                            : "检测到视频容器正在加载中……";
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }

                    // 3.3 若当前是讨论或测试题/测验/作业/考试页面（且已确认无视频）
                    bool hasUnvisitedVideoTab = FindNextVideoTab(tabs) != null;
                    if (autoPlayAndAdvance && !hasPendingVideoElement && !hasUnvisitedVideoTab && (isQuizOrDiscussionPage || hasQuizContent))
                    {
                        if (PauseOnQuizTab)
                        {
                            readingProbeKey = null;
                            isRunning = false;
                            monitorTimer.Stop();
                            snap.StatusMessage = "检测到讨论或测验页面，已按「遇测验停下」暂停在当前页。";
                            UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                            return snap;
                        }

                        string skipKey = browser.Source + "\n" + snap.ChapterTitle + "\n" + snap.StepTabTitle + "\nSKIP";
                        if (lastReadingAdvanceKey == skipKey)
                        {
                            snap.StatusMessage = "已触发跳过讨论/测试题，正在等待章节切换……";
                        }
                        else if (readingProbeKey != skipKey)
                        {
                            readingProbeKey = skipKey;
                            lastReadingAdvanceKey = null;
                            snap.StatusMessage = "检测到讨论/测试题且无视频，正在确认跳过……";
                        }
                        else
                        {
                            ScannedTabInfo nextContentTab = FindNextNonQuizTab(tabs);
                            if (nextContentTab != null)
                            {
                                bool tabClicked = await ClickTabByInfoAsync(browser, nextContentTab);
                                if (version != playbackVersion || disposed) return snap;
                                if (tabClicked)
                                {
                                    MarkTabVisited(nextContentTab);
                                    readingProbeKey = null;
                                    lastAdvanceUtc = DateTime.UtcNow;
                                    lastAdvanceContextKey = currentContextKey;
                                    snap.StatusMessage = "已跳过讨论/测试题，切换到同章下一标签页：" + nextContentTab.Title;
                                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                                    return snap;
                                }
                            }

                            var skipAdvance = await AdvanceToNextChapterAsync(browser);
                            if (version != playbackVersion || disposed) return snap;
                            snap.SwitchedNextChapter = skipAdvance.Item1;
                            snap.NextChapterTitle = skipAdvance.Item2;
                            snap.CourseAllCompleted = skipAdvance.Item3;
                            if (snap.SwitchedNextChapter)
                            {
                                lastReadingAdvanceKey = skipKey;
                                lastAdvanceUtc = DateTime.UtcNow;
                                lastAdvanceContextKey = currentContextKey;
                                snap.ChapterTitle = !String.IsNullOrEmpty(snap.NextChapterTitle) ? snap.NextChapterTitle : snap.ChapterTitle;
                                snap.StatusMessage = "已自动跳过讨论/测试题，切换到下一节：" + snap.ChapterTitle;
                            }
                            else if (snap.CourseAllCompleted)
                            {
                                isRunning = false;
                                monitorTimer.Stop();
                                snap.StatusMessage = "已跳过最后一项讨论/测试题，当前课程全部章节已处理完毕。";
                            }
                            else
                            {
                                readingProbeKey = null;
                                snap.StatusMessage = "未找到下一节入口，已停在当前讨论/测试题页。";
                            }
                        }
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }

                    // 3.4 检查是否为纯教材/课件/PPT页签（无未完成视频且非测验讨论页面）
                    bool isPureReadingTab = !String.IsNullOrEmpty(snap.StepTabTitle) &&
                        System.Text.RegularExpressions.Regex.IsMatch(snap.StepTabTitle, @"^(?:\d+\s*)?(?:教材|导读|课件|图文|阅读|资料|讲义|文档|PPT|简化版)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    bool canTreatAsFinishedNonVideoPage = canAdvanceReading || advancedFromCompletedVideoTabInChapter || isPureReadingTab;
                    if (autoPlayAndAdvance && canTreatAsFinishedNonVideoPage && !hasVideoOrQuiz && !hasQuizContent && !hasUnvisitedVideoTab)
                    {
                        string key = browser.Source + "\n" + snap.ChapterTitle + "\n" + snap.StepTabTitle;
                        if (lastReadingAdvanceKey == key)
                        {
                            snap.StatusMessage = "已触发「下一节」，正在等待章节切换。";
                        }
                        else if (readingProbeKey != key)
                        {
                            readingProbeKey = key;
                            lastReadingAdvanceKey = null;
                            snap.StatusMessage = "检测到教材或课件页，正在确认无需播放视频……";
                        }
                        else
                        {
                            // 若同章节后续还有非测验、非讨论的内容页签（例如其它资料/简化版），继续切换浏览
                            ScannedTabInfo nextContentTab = advancedFromCompletedVideoTabInChapter
                                ? FindNextNonQuizTab(tabs)
                                : FindNextTabRequiringStudy(tabs);
                            if (nextContentTab != null)
                            {
                                bool tabClicked = await ClickTabByInfoAsync(browser, nextContentTab);
                                if (version != playbackVersion || disposed) return snap;
                                if (tabClicked)
                                {
                                    MarkTabVisited(nextContentTab);
                                    readingProbeKey = null;
                                    lastAdvanceUtc = DateTime.UtcNow;
                                    lastAdvanceContextKey = currentContextKey;
                                    snap.StatusMessage = "当前页签已阅读完成，切换到同章下一标签页：" + nextContentTab.Title;
                                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                                    return snap;
                                }
                            }

                            // 全部非测验页签已看完，检查是否需要在测验页签停下
                            ScannedTabInfo pendingQuizTabInReading = FindFirstQuizTab(tabs);
                            if (PauseOnQuizTab && pendingQuizTabInReading != null && !pendingQuizTabInReading.IsActive)
                            {
                                bool quizClicked = await ClickTabByInfoAsync(browser, pendingQuizTabInReading);
                                if (version != playbackVersion || disposed) return snap;
                                if (quizClicked)
                                {
                                    isRunning = false;
                                    monitorTimer.Stop();
                                    snap.StatusMessage = "本节学习内容已完成，已停在测验页签「" + pendingQuizTabInReading.Title + "」，可点击「开始答题」。";
                                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                                    return snap;
                                }
                            }

                            // 优先使用页内唯一「下一节」按钮（滚到底再点），若不存在则通过课程目录树切到下一小节
                            if (canAdvanceReading)
                            {
                                string nextRaw = await browser.ExecuteScriptAsync(BuildClickReadingNextScript());
                                if (version != playbackVersion || disposed) return snap;
                                var nextData = serializer.Deserialize<Dictionary<string, object>>(serializer.Deserialize<string>(nextRaw));
                                snap.SwitchedNextChapter = GetBool(nextData, "clickedReadingNext");
                                if (snap.SwitchedNextChapter) lastReadingAdvanceKey = key;
                                else readingProbeKey = null;
                                snap.StatusMessage = snap.SwitchedNextChapter
                                    ? "已滚到教材或课件页底部，并点击「下一节」。"
                                    : "页面已变化，正在重新检查。";
                            }
                            else
                            {
                                var treeAdvance = await AdvanceToNextChapterAsync(browser);
                                if (version != playbackVersion || disposed) return snap;
                                snap.SwitchedNextChapter = treeAdvance.Item1;
                                snap.NextChapterTitle = treeAdvance.Item2;
                                snap.CourseAllCompleted = treeAdvance.Item3;
                                if (snap.SwitchedNextChapter)
                                {
                                    lastReadingAdvanceKey = key;
                                    lastAdvanceUtc = DateTime.UtcNow;
                                    lastAdvanceContextKey = currentContextKey;
                                    snap.ChapterTitle = !String.IsNullOrEmpty(snap.NextChapterTitle) ? snap.NextChapterTitle : snap.ChapterTitle;
                                    string quizHint = pendingQuizTabInReading != null ? "（提示：上一节含测验页签，记得稍后作答）" : "";
                                    snap.StatusMessage = "本节非视频页签已看完，已自动切换到下一节：" + snap.ChapterTitle + quizHint;
                                }
                                else if (snap.CourseAllCompleted)
                                {
                                    isRunning = false;
                                    monitorTimer.Stop();
                                    snap.StatusMessage = "当前课程全部章节已学习完毕。";
                                }
                                else
                                {
                                    readingProbeKey = null;
                                    snap.StatusMessage = "未能找到下一节入口，请手动切换章节。";
                                }
                            }
                        }
                    }
                    else
                    {
                        readingProbeKey = null;
                        snap.StatusMessage = "未找到可访问的视频，当前页没有可自动前进的教材或课件。";
                    }
                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                    return snap;
                }

                // 页面已有视频，清空教材翻页状态
                readingProbeKey = null;
                lastReadingAdvanceKey = null;

                // 4. 从全部已去重视频中按顺序挑选下一个待播视频（两阶段调度核心）
                bool hasAnyJobMarkedVideo = false;
                for (int i = 0; i < allVideos.Count; i++)
                {
                    if (allVideos[i].HasJobMarker)
                    {
                        hasAnyJobMarkedVideo = true;
                        break;
                    }
                }

                int targetIdx = -1;
                int finishedCount = 0;
                for (int i = 0; i < allVideos.Count; i++)
                {
                    ScannedVideoInfo v = allVideos[i];
                    bool vEnded = v.IsEnded || (v.Duration > 0.5 && v.CurrentTime >= v.Duration - 0.15);
                    bool vDone = v.HasJobMarker ? v.JobFinished : vEnded;
                    if (vDone)
                    {
                        finishedCount++;
                    }
                    else if (targetIdx < 0)
                    {
                        targetIdx = i;
                    }
                }

                // 如果有显式的视频任务点容器统计且未全部变绿，检查是否还有隐含未完成的任务点
                int unfinishedVideoJobs = Math.Max(0, totalVideoJobs - finishedVideoJobs);
                bool allVideosDone = (targetIdx < 0) && (unfinishedVideoJobs == 0);

                // 如果找不到具体未完成视频，但页面级没有明确标绿（兼容无 .ans-attach-ct 的普通页面/预览页）
                bool effectivePageFinished = allVideosDone && (hasAnyJobMarkedVideo ? true : (topJobFinished || chapterFinished));

                if (targetIdx >= 0)
                {
                    ScannedVideoInfo target = allVideos[targetIdx];
                    snap.CurrentVideoIndex = targetIdx + 1;
                    snap.IsPaused = target.IsPaused;
                    snap.IsEnded = target.IsEnded;
                    snap.CurrentTime = target.CurrentTime;
                    snap.Duration = target.Duration;
                    snap.JobFinished = target.JobFinished;

                    bool targetReachedEnd = target.IsEnded || (target.Duration > 0.5 && target.CurrentTime >= target.Duration - 0.15);
                    int waitLimit = preview != null ? MaxWaitJobFinishTicks : MaxWaitPageVideoFinishTicks;
                    if (targetReachedEnd && !target.JobFinished)
                    {
                        // 当前视频已经播到底，等待平台确认该视频任务点变绿
                        endedWithoutJobFinishTicks++;
                        if (endedWithoutJobFinishTicks >= waitLimit)
                        {
                            isRunning = false;
                            monitorTimer.Stop();
                            snap.StatusMessage = allVideos.Count > 1
                                ? String.Format("第 {0}/{1} 个视频已播完，但无法确认平台任务完成状态，已停在原页避免漏任务点。", targetIdx + 1, allVideos.Count)
                                : "视频已结束，但无法确认平台任务完成状态，已停在原页避免漏任务点。";
                        }
                        else
                        {
                            snap.StatusMessage = allVideos.Count > 1
                                ? String.Format("第 {0}/{1} 个视频播放完毕，正在等待平台确认完成（{2}/{3}）……", targetIdx + 1, allVideos.Count, endedWithoutJobFinishTicks, waitLimit)
                                : String.Format("视频播放完毕，正在等待平台确认任务完成状态（{0}/{1}）……", endedWithoutJobFinishTicks, waitLimit);
                        }
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }

                    // 当前目标视频尚未播完 -> 串行执行播放控制（仅播 target，暂停其余视频）
                    endedWithoutJobFinishTicks = 0;
                    double effectiveRate = target.CannotAccelerate ? 1.0 : targetPlaybackRate;

                    if (autoPlayAndAdvance && preview == null)
                    {
                        // 1) 若当前激活的视频切换了，或者有其他视频可能在播放，先暂停所有非目标视频并清理旧高亮
                        bool targetChanged = (activeTargetFrameIndex != target.FrameIndex || !String.Equals(activeTargetVid, target.Vid, StringComparison.Ordinal));
                        if (targetChanged)
                        {
                            await PauseOtherVideosAsync(browser, frames, target.FrameIndex, target.Vid);
                            if (version != playbackVersion || disposed) return snap;
                            activeTargetFrameIndex = target.FrameIndex;
                            activeTargetVid = target.Vid;
                        }

                        // 2) 检查缓冲/卡顿自愈
                        bool forceKick = false;
                        if (String.Equals(lastTargetVid, target.Vid, StringComparison.Ordinal))
                        {
                            if (!target.IsPaused && !target.IsEnded && Math.Abs(target.CurrentTime - lastTargetTime) < 0.05)
                            {
                                stalledTicks++;
                                if (stalledTicks >= MaxStalledTicks)
                                {
                                    forceKick = true;
                                    stalledTicks = 0;
                                }
                            }
                            else
                            {
                                stalledTicks = 0;
                            }
                        }
                        else
                        {
                            lastTargetVid = target.Vid;
                            stalledTicks = 0;
                        }
                        lastTargetTime = target.CurrentTime;

                        string badgeText = allVideos.Count > 1
                            ? String.Format("▶ 正在自动播放 第 {0}/{1} 个视频 ({2:0.##}x)", targetIdx + 1, allVideos.Count, effectiveRate)
                            : String.Format("▶ 正在自动播放 ({0:0.##}x)", effectiveRate);

                        // 3) 若阶段 1 已对唯一单视频立即起播且未触发卡顿自愈，本轮跳过重复触发
                        if (!(target.ImmediatePlayed && !forceKick && allVideos.Count == 1))
                        {
                            string playScript = BuildPlayVideoScript(target.Vid, effectiveRate, forceKick, targetChanged, badgeText);
                            string playRaw = null;
                            if (target.FrameIndex < 0)
                            {
                                playRaw = await browser.ExecuteScriptAsync(playScript);
                            }
                            else if (target.FrameIndex < frames.Count)
                            {
                                playRaw = await WebViewFrameRegistry.ExecuteCourseFrameScriptAsync(frames[target.FrameIndex], playScript);
                            }
                            if (version != playbackVersion || disposed) return snap;

                            if (!String.IsNullOrEmpty(playRaw) && playRaw != "null")
                            {
                                try
                                {
                                    string playJson = serializer.Deserialize<string>(playRaw);
                                    var playData = serializer.Deserialize<Dictionary<string, object>>(playJson);
                                    if (playData != null && GetBool(playData, "found"))
                                    {
                                        snap.IsPaused = GetBool(playData, "paused");
                                        snap.IsEnded = GetBool(playData, "ended");
                                        snap.CurrentTime = GetDouble(playData, "currentTime");
                                        snap.Duration = GetDouble(playData, "duration");
                                    }
                                }
                                catch (Exception)
                                {
                                }
                            }
                        }
                    }

                    string progressBrief = null;
                    if (snap.IsPaused)
                    {
                        snap.StatusMessage = autoPlayAndAdvance
                            ? String.Format("已向第 {0}/{1} 个视频发送播放指令……", targetIdx + 1, allVideos.Count)
                            : "当前视频已暂停。";
                    }
                    else
                    {
                        string progress = snap.Duration > 0
                            ? String.Format("{0:F1}s / {1:F1}s", snap.CurrentTime, snap.Duration)
                            : String.Format("{0:F1}s", snap.CurrentTime);
                        string rateNote = target.CannotAccelerate
                            ? "1x·防风控原速"
                            : String.Format("{0:0.##}x", effectiveRate);
                        if (allVideos.Count > 1)
                        {
                            snap.StatusMessage = String.Format("正在播放第 {0}/{1} 个视频（{2}，{3}）[本页已完成 {4}/{1}]",
                                targetIdx + 1, allVideos.Count, progress, rateNote, finishedCount);
                            progressBrief = String.Format("▶ 第{0}/{1}个 {2:F0}/{3:F0}s ({4})",
                                targetIdx + 1, allVideos.Count, snap.CurrentTime, snap.Duration, rateNote);
                        }
                        else
                        {
                            snap.StatusMessage = String.Format("正在连续播放（{0}，{1}）{2}",
                                progress, rateNote, snap.JobFinished ? " [平台标记：已完成]" : " [平台标记：学习中]");
                            progressBrief = String.Format("▶ {0:F0}/{1:F0}s ({2})",
                                snap.CurrentTime, snap.Duration, rateNote);
                        }
                    }
                    if (version == playbackVersion && !disposed) UpdateUi(snap.ChapterTitle, snap.StatusMessage, progressBrief);
                    return snap;
                }

                // 5. 所有可见视频均已结束，检查是否还有未加载/未完成视频任务点或页级完成标记
                snap.CurrentVideoIndex = allVideos.Count;
                snap.IsPaused = true;
                snap.IsEnded = true;
                snap.JobFinished = effectivePageFinished;
                if (allVideos.Count > 0)
                {
                    ScannedVideoInfo lastV = allVideos[allVideos.Count - 1];
                    snap.CurrentTime = lastV.CurrentTime;
                    snap.Duration = lastV.Duration;
                }

                if (!allVideosDone || !effectivePageFinished)
                {
                    if (unfinishedVideoJobs > 0)
                    {
                        snap.StatusMessage = String.Format("本页已见视频播完，仍有 {0} 个视频任务点未完成或未加载，正在等待……", unfinishedVideoJobs);
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }

                    int waitLimitEnd = preview != null ? MaxWaitJobFinishTicks : MaxWaitPageVideoFinishTicks;
                    endedWithoutJobFinishTicks++;
                    if (endedWithoutJobFinishTicks >= waitLimitEnd)
                    {
                        isRunning = false;
                        monitorTimer.Stop();
                        snap.StatusMessage = "视频已结束，但无法确认平台任务完成状态，已停在原页避免漏任务点。";
                    }
                    else
                    {
                        snap.StatusMessage = String.Format("视频播放完毕，正在等待平台确认任务完成状态（{0}/{1}）……", endedWithoutJobFinishTicks, waitLimitEnd);
                    }
                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                    return snap;
                }

                // 6. 当前页签所有视频与任务点均已确认完成！
                endedWithoutJobFinishTicks = 0;
                if (!autoPlayAndAdvance)
                {
                    snap.StatusMessage = "当前视频已播放完成，且平台任务状态已确认为完成。";
                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                    return snap;
                }

                // 6.1 先检查同章节中是否还有未访问的非测验、非讨论页签（例如 2 （简化版）... 或 2 PPT）
                ScannedTabInfo nextNonQuizTab = FindNextNonQuizTab(tabs);
                if (nextNonQuizTab != null)
                {
                    bool switchedTab = await ClickTabByInfoAsync(browser, nextNonQuizTab);
                    if (version != playbackVersion || disposed) return snap;
                    if (switchedTab)
                    {
                        MarkTabVisited(nextNonQuizTab);
                        advancedFromCompletedVideoTabInChapter = true;
                        lastAdvanceUtc = DateTime.UtcNow;
                        lastAdvanceContextKey = currentContextKey;
                        activeTargetFrameIndex = -2;
                        activeTargetVid = "";
                        snap.SwitchedToVideoTab = true;
                        snap.StatusMessage = "本页签任务点已全部完成，正在切换到同章下一标签页：" + nextNonQuizTab.Title;
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }
                }

                // 6.2 同章非测验页签全部处理完毕，检查是否存在测验页签且用户勾选了“遇测验停下”
                ScannedTabInfo pendingQuizTab = FindFirstQuizTab(tabs);
                if (PauseOnQuizTab && pendingQuizTab != null && !pendingQuizTab.IsActive)
                {
                    bool switchedQuiz = await ClickTabByInfoAsync(browser, pendingQuizTab);
                    if (version != playbackVersion || disposed) return snap;
                    if (switchedQuiz)
                    {
                        MarkTabVisited(pendingQuizTab);
                        isRunning = false;
                        monitorTimer.Stop();
                        snap.StatusMessage = "本节全部视频已看完，已停在测验页签「" + pendingQuizTab.Title + "」，可点击「开始答题」。";
                        UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                        return snap;
                    }
                }

                // 6.3 若当前就停在测验页签且勾选了遇测验停下
                if (PauseOnQuizTab && pendingQuizTab != null && pendingQuizTab.IsActive)
                {
                    isRunning = false;
                    monitorTimer.Stop();
                    snap.StatusMessage = "本节全部视频已看完，当前处于测验页签「" + pendingQuizTab.Title + "」，可点击「开始答题」。";
                    UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                    return snap;
                }

                // 6.4 全部完成，切换下一小节
                var advanceResult = await AdvanceToNextChapterAsync(browser);
                if (version != playbackVersion || disposed) return snap;
                snap.SwitchedNextChapter = advanceResult.Item1;
                snap.NextChapterTitle = advanceResult.Item2;
                snap.CourseAllCompleted = advanceResult.Item3;

                if (snap.SwitchedNextChapter)
                {
                    Form previewWindow = preview != null && !preview.IsDisposed ? preview.FindForm() : null;
                    if (previewWindow != null) previewWindow.Close();
                    lastAdvanceUtc = DateTime.UtcNow;
                    lastAdvanceContextKey = currentContextKey;
                    activeTargetFrameIndex = -2;
                    activeTargetVid = "";
                    snap.ChapterTitle = !String.IsNullOrEmpty(snap.NextChapterTitle) ? snap.NextChapterTitle : snap.ChapterTitle;
                    string quizHint = pendingQuizTab != null ? "（提示：上一节含测验页签，记得稍后作答）" : "";
                    snap.StatusMessage = "平台已确认本节全部完成，已自动切换到下一节：" + snap.ChapterTitle + quizHint;
                }
                else if (snap.CourseAllCompleted)
                {
                    isRunning = false;
                    monitorTimer.Stop();
                    snap.StatusMessage = "平台已确认本节完成，当前课程全部章节已播放完毕。";
                }
                else
                {
                    isRunning = false;
                    monitorTimer.Stop();
                    snap.StatusMessage = "平台已确认完成，但未找到下一节入口，已停在当前页。";
                }

                UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                return snap;
            }
            catch (Exception ex)
            {
                snap.StatusMessage = "课程播放巡检异常：" + ex.Message;
                if (version == playbackVersion && !disposed) UpdateUi(snap.ChapterTitle, snap.StatusMessage);
                return snap;
            }
        }

        private void MarkActiveTabVisited(List<ScannedTabInfo> tabs, string fallbackStepTitle)
        {
            if (tabs != null && tabs.Count > 0)
            {
                for (int i = 0; i < tabs.Count; i++)
                {
                    if (tabs[i].IsActive)
                    {
                        MarkTabVisited(tabs[i]);
                        return;
                    }
                }
            }
            if (!String.IsNullOrEmpty(fallbackStepTitle))
            {
                visitedTabKeys.Add("title:" + fallbackStepTitle);
            }
        }

        private void MarkTabVisited(ScannedTabInfo tab)
        {
            if (tab == null) return;
            visitedTabKeys.Add(GetTabKey(tab));
        }

        private bool IsTabVisited(ScannedTabInfo tab)
        {
            if (tab == null) return false;
            return visitedTabKeys.Contains(GetTabKey(tab));
        }

        private static string GetTabKey(ScannedTabInfo tab)
        {
            return !String.IsNullOrEmpty(tab.Id)
                ? "id:" + tab.Id
                : "idx:" + tab.Index + ":" + tab.Title;
        }

        private ScannedTabInfo FindNextVideoTab(List<ScannedTabInfo> tabs)
        {
            if (tabs == null || tabs.Count == 0) return null;
            int activeIdx = GetActiveTabIndex(tabs);
            for (int i = activeIdx + 1; i < tabs.Count; i++)
            {
                if (!tabs[i].IsActive && !IsTabVisited(tabs[i]) && tabs[i].IsVideoTab)
                {
                    return tabs[i];
                }
            }
            for (int i = 0; i < activeIdx; i++)
            {
                if (!tabs[i].IsActive && !IsTabVisited(tabs[i]) && tabs[i].IsVideoTab)
                {
                    return tabs[i];
                }
            }
            return null;
        }

        private ScannedTabInfo FindNextNonQuizTab(List<ScannedTabInfo> tabs)
        {
            if (tabs == null || tabs.Count == 0) return null;
            int activeIdx = GetActiveTabIndex(tabs);
            for (int i = activeIdx + 1; i < tabs.Count; i++)
            {
                if (!tabs[i].IsActive && !tabs[i].IsQuizTab && !tabs[i].IsDiscussionTab && !IsTabVisited(tabs[i]))
                {
                    return tabs[i];
                }
            }
            return null;
        }

        private ScannedTabInfo FindNextTabRequiringStudy(List<ScannedTabInfo> tabs)
        {
            if (tabs == null || tabs.Count == 0) return null;
            int activeIdx = GetActiveTabIndex(tabs);
            for (int i = activeIdx + 1; i < tabs.Count; i++)
            {
                if (!tabs[i].IsActive && !tabs[i].IsQuizTab && !tabs[i].IsDiscussionTab && !IsTabVisited(tabs[i]) && tabs[i].IsVideoTab)
                {
                    return tabs[i];
                }
            }
            return null;
        }

        private static ScannedTabInfo FindFirstQuizTab(List<ScannedTabInfo> tabs)
        {
            if (tabs == null) return null;
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].IsQuizTab) return tabs[i];
            }
            return null;
        }

        private static int GetActiveTabIndex(List<ScannedTabInfo> tabs)
        {
            for (int i = 0; i < tabs.Count; i++)
            {
                if (tabs[i].IsActive) return i;
            }
            return -1;
        }

        private static async Task<bool> ClickTabByInfoAsync(WebView2 view, ScannedTabInfo tab)
        {
            var serializer = new JavaScriptSerializer();
            string idJson = serializer.Serialize(tab.Id ?? "");
            string titleJson = serializer.Serialize(tab.Title ?? "");
            string script = @"(function(){
                function clean(s){return String(s||'').replace(/\s+/g,' ').trim();}
                function isVisible(el){
                    if(!el||!el.isConnected)return false;
                    var st=el.ownerDocument.defaultView.getComputedStyle(el);
                    return st.display!=='none'&&st.visibility!=='hidden'&&el.getClientRects().length>0;
                }
                var targetId=" + idJson + @";
                var targetTitle=" + titleJson + @";
                var targetIdx=" + tab.Index + @";
                var el=null;
                if(targetId){
                    var byId=document.getElementById(targetId);
                    if(isVisible(byId)) el=byId;
                }
                if(!el){
                    var dcts=Array.from(document.querySelectorAll('[id^=""dct""]')).filter(function(t){return /^dct\d+$/.test(t.id)&&isVisible(t);});
                    var tabs=dcts.length>0?dcts:Array.from(document.querySelectorAll('.prev_white, .tabtags span, .tabtags [role=""tab""]')).filter(isVisible);
                    if(targetIdx>=0 && targetIdx<tabs.length){
                        var cand=tabs[targetIdx];
                        var candTitle=clean(cand.getAttribute('title')||cand.getAttribute('aria-label')||cand.innerText);
                        if(!targetTitle || candTitle===targetTitle) el=cand;
                    }
                    if(!el && targetTitle){
                        el=tabs.find(function(t){return clean(t.getAttribute('title')||t.getAttribute('aria-label')||t.innerText)===targetTitle;})||null;
                    }
                }
                if(!el) return false;
                try{el.scrollIntoView({block:'nearest',behavior:'instant'});}catch(e){}
                el.click();
                return true;
            })()";
            string raw = await view.ExecuteScriptAsync(script);
            return raw == "true";
        }

        private static async Task PauseOtherVideosAsync(WebView2 view, List<CoreWebView2Frame> frames, int keepFrameIndex, string keepVid)
        {
            string vidJson = new JavaScriptSerializer().Serialize(keepVid ?? "");
            string scriptKeepThis = @"(function(){
                var keepVid=" + vidJson + @";
                function clearMarks(d){
                    try{
                        d.querySelectorAll('[data-csd-badge]').forEach(function(b){if(b.parentNode)b.parentNode.removeChild(b);});
                        d.querySelectorAll('[data-csd-highlight]').forEach(function(h){h.style.outline='';h.removeAttribute('data-csd-highlight');});
                    }catch(e){}
                }
                function scan(d,depth){
                    if(!d||depth>5)return;
                    clearMarks(d);
                    try{
                        d.querySelectorAll('video').forEach(function(v){
                            if(!keepVid || v.getAttribute('data-csd-vid')!==keepVid){
                                try{v.pause();}catch(e){}
                            }
                        });
                        d.querySelectorAll('iframe').forEach(function(f){try{if(f.contentDocument)scan(f.contentDocument,depth+1);}catch(e){}});
                    }catch(e){}
                }
                scan(document,0);
                return true;
            })()";
            string scriptPauseAll = @"(function(){
                function clearMarks(d){
                    try{
                        d.querySelectorAll('[data-csd-badge]').forEach(function(b){if(b.parentNode)b.parentNode.removeChild(b);});
                        d.querySelectorAll('[data-csd-highlight]').forEach(function(h){h.style.outline='';h.removeAttribute('data-csd-highlight');});
                    }catch(e){}
                }
                function scan(d,depth){
                    if(!d||depth>5)return;
                    clearMarks(d);
                    try{
                        d.querySelectorAll('video').forEach(function(v){try{v.pause();}catch(e){}});
                        d.querySelectorAll('iframe').forEach(function(f){try{if(f.contentDocument)scan(f.contentDocument,depth+1);}catch(e){}});
                    }catch(e){}
                }
                scan(document,0);
                return true;
            })()";

            try
            {
                await view.ExecuteScriptAsync(keepFrameIndex == -1 ? scriptKeepThis : scriptPauseAll);
            }
            catch (Exception) { }

            if (frames == null) return;
            for (int i = 0; i < frames.Count; i++)
            {
                try
                {
                    await WebViewFrameRegistry.ExecuteCourseFrameScriptAsync(
                        frames[i],
                        keepFrameIndex == i ? scriptKeepThis : scriptPauseAll);
                }
                catch (Exception) { }
            }
        }

        private static void AppendVideosFromDict(
            Dictionary<string, object> dict,
            int frameIndex,
            List<ScannedVideoInfo> targetList,
            HashSet<string> seenVids)
        {
            if (dict == null) return;
            object rawList;
            if (!dict.TryGetValue("videos", out rawList) || rawList == null) return;
            var arr = rawList as object[];
            if (arr == null)
            {
                var col = rawList as System.Collections.ArrayList;
                if (col == null) return;
                arr = col.ToArray();
            }
            for (int i = 0; i < arr.Length; i++)
            {
                var item = arr[i] as Dictionary<string, object>;
                if (item == null) continue;
                string vid = GetString(item, "vid");
                if (!String.IsNullOrEmpty(vid))
                {
                    if (seenVids.Contains(vid)) continue;
                    seenVids.Add(vid);
                }
                var info = new ScannedVideoInfo
                {
                    Vid = vid,
                    FrameIndex = frameIndex,
                    HasJobMarker = GetBool(item, "hasJobMarker"),
                    JobFinished = GetBool(item, "jobFinished"),
                    CannotAccelerate = GetBool(item, "cannotAccelerate"),
                    IsPaused = GetBool(item, "paused"),
                    IsEnded = GetBool(item, "ended"),
                    CurrentTime = GetDouble(item, "currentTime"),
                    Duration = GetDouble(item, "duration"),
                    ReadyState = GetInt(item, "readyState"),
                    PlaybackRate = GetDouble(item, "playbackRate"),
                    ImmediatePlayed = GetBool(item, "immediatePlayed")
                };
                targetList.Add(info);
            }
        }

        private static List<ScannedTabInfo> ParseTabsFromDict(Dictionary<string, object> dict)
        {
            var result = new List<ScannedTabInfo>();
            if (dict == null) return result;
            object rawList;
            if (!dict.TryGetValue("tabs", out rawList) || rawList == null) return result;
            var arr = rawList as object[];
            if (arr == null)
            {
                var col = rawList as System.Collections.ArrayList;
                if (col == null) return result;
                arr = col.ToArray();
            }
            for (int i = 0; i < arr.Length; i++)
            {
                var item = arr[i] as Dictionary<string, object>;
                if (item == null) continue;
                result.Add(new ScannedTabInfo
                {
                    Index = GetInt(item, "index"),
                    Id = GetString(item, "id"),
                    Title = GetString(item, "title"),
                    IsActive = GetBool(item, "isActive"),
                    IsQuizTab = GetBool(item, "isQuizTab"),
                    IsVideoTab = GetBool(item, "isVideoTab"),
                    IsDiscussionTab = GetBool(item, "isDiscussionTab")
                });
            }
            return result;
        }

        private void UpdateUi(string chapterTitle, string statusText, string progressBrief = null)
        {
            if (chapterLabel != null)
            {
                string baseText = String.IsNullOrWhiteSpace(chapterTitle)
                    ? "当前章节：未识别"
                    : "当前章节：" + chapterTitle;
                chapterLabel.Text = String.IsNullOrWhiteSpace(progressBrief)
                    ? baseText
                    : baseText + "  ｜  " + progressBrief;
            }
            if (statusLabel != null && !String.IsNullOrWhiteSpace(statusText))
            {
                statusLabel.Text = statusText;
            }
        }

        internal static bool IsValidChaoxingUrl(WebView2 view)
        {
            if (view == null || view.CoreWebView2 == null || view.Source == null) return false;
            Uri current;
            if (!Uri.TryCreate(view.Source.ToString(), UriKind.Absolute, out current)) return false;
            if (current.Scheme != Uri.UriSchemeHttps) return false;
            return current.Host.Equals("chaoxing.com", StringComparison.OrdinalIgnoreCase) ||
                   current.Host.EndsWith(".chaoxing.com", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 暂停页面、所有同源子框架以及所有跨子域 CoreWebView2Frame 中的全部视频，并返回当前章节标题。
        /// </summary>
        private static async Task<Tuple<string, bool>> PauseVideosInPageAsync(WebView2 view, Func<string, string> guard = null)
        {
            string script = @"(function(){
                function clean(s){return String(s||'').replace(/\s+/g,' ').trim();}
                var found=0;
                var stillPlaying=0;
                function scanPause(d,depth){
                    if(!d||depth>5)return;
                    try{
                        d.querySelectorAll('[data-csd-badge]').forEach(function(b){if(b.parentNode)b.parentNode.removeChild(b);});
                        d.querySelectorAll('[data-csd-highlight]').forEach(function(h){h.style.outline='';h.removeAttribute('data-csd-highlight');});
                    }catch(e){}
                    try{
                        d.querySelectorAll('video').forEach(function(v){
                            found++;
                            v.setAttribute('data-csd-paused','');
                            try{v.pause();}catch(e){}
                            if(!v.paused) stillPlaying++;
                        });
                        d.querySelectorAll('iframe').forEach(function(f){try{if(f.contentDocument)scanPause(f.contentDocument,depth+1);}catch(e){}});
                    }catch(e){}
                }
                scanPause(document,0);
                var active=document.querySelector('#coursetree .posCatalog_active .posCatalog_name, .posCatalog_active .posCatalog_name, .posCatalog_active');
                return JSON.stringify({chapter:active?clean(active.getAttribute('title')||active.innerText):'',found:found,stillPlaying:stillPlaying});
            })()";
            var serializer = new JavaScriptSerializer();
            string raw = await view.ExecuteScriptAsync(guard == null ? script : guard(script));
            string json = serializer.Deserialize<string>(raw);
            if (String.IsNullOrEmpty(json)) return Tuple.Create("", false);
            var top = serializer.Deserialize<Dictionary<string, object>>(json);
            int found = GetInt(top, "found");
            int stillPlaying = GetInt(top, "stillPlaying");
            foreach (var frame in WebViewFrameRegistry.GetAliveFrames(view))
            {
                try
                {
                    string frameRaw = await WebViewFrameRegistry.ExecuteCourseFrameScriptAsync(frame, script);
                    string frameJson = serializer.Deserialize<string>(frameRaw);
                    if (String.IsNullOrEmpty(frameJson)) continue;
                    var frameStatus = serializer.Deserialize<Dictionary<string, object>>(frameJson);
                    found += GetInt(frameStatus, "found");
                    stillPlaying += GetInt(frameStatus, "stillPlaying");
                }
                catch (Exception) { }
            }
            return Tuple.Create(GetString(top, "chapter"), found > 0 && stillPlaying == 0);
        }

        /// <summary>
        /// 在平台确认当前任务完成后，切换到下一小节。
        /// 返回 Tuple(是否成功触发切换, 下一节标题, 是否已学完全部章节)。
        /// </summary>
        private static async Task<Tuple<bool, string, bool>> AdvanceToNextChapterAsync(WebView2 view)
        {
            string script = @"(function(){
                function clean(s){return String(s||'').replace(/\s+/g,' ').trim();}
                function isVisible(el){
                    if(!el||!el.isConnected)return false;
                    var st=el.ownerDocument.defaultView.getComputedStyle(el);
                    return st.display!=='none'&&st.visibility!=='hidden'&&el.getClientRects().length>0;
                }
                // 优先通过左侧课程目录树 #coursetree 切换到下一小节
                var nodes=Array.from(document.querySelectorAll('#coursetree .posCatalog_select:not(.firstLayer), .coursetree .posCatalog_select:not(.firstLayer), .chapter-item'));
                if(nodes.length>0){
                    var activeIdx=nodes.findIndex(function(el){return el.classList.contains('posCatalog_active')||el.classList.contains('active');});
                    if(activeIdx>=0){
                        if(activeIdx+1>=nodes.length){
                            return JSON.stringify({switched:false,nextTitle:'',allCompleted:true});
                        }
                        var nextNode=nodes[activeIdx+1];
                        var clickTarget=nextNode.querySelector('.posCatalog_name')||nextNode;
                        var nextTitle=clean(clickTarget.getAttribute('title')||clickTarget.innerText);
                        clickTarget.click();
                        return JSON.stringify({switched:true,nextTitle:nextTitle,allCompleted:false});
                    }
                }
                // 备选：点击页面下方的“下一节”按钮
                var nextBtn=document.querySelector('#prevNextFocusNext, #right1, .nextChapter');
                if(nextBtn&&isVisible(nextBtn)){
                    nextBtn.click();
                    var activeAfter=document.querySelector('#coursetree .posCatalog_active .posCatalog_name, .posCatalog_active .posCatalog_name, .posCatalog_active');
                    var titleAfter=activeAfter?clean(activeAfter.getAttribute('title')||activeAfter.innerText):'';
                    return JSON.stringify({switched:true,nextTitle:titleAfter,allCompleted:false});
                }
                return JSON.stringify({switched:false,nextTitle:'',allCompleted:false});
            })()";
            string rawJson = await view.ExecuteScriptAsync(script);
            var serializer = new JavaScriptSerializer();
            string json = serializer.Deserialize<string>(rawJson);
            var data = serializer.Deserialize<Dictionary<string, object>>(json);
            return Tuple.Create(
                GetBool(data, "switched"),
                GetString(data, "nextTitle"),
                GetBool(data, "allCompleted"));
        }

        // 在每个学习通网页和视频子框架监听播放事件。由控制器或工具栏写入 window.__csdTargetRate 同步倍速。
        internal const string DefaultVideoSpeedScript = @"(function(){
            if(location.protocol !== 'https:' || !/(^|\.)chaoxing\.com$/i.test(location.hostname)) return;
            if(typeof window.__csdTargetRate !== 'number') window.__csdTargetRate = 2;
            document.addEventListener('play', function(event){
                var video=event.target;
                if(video && video.tagName==='VIDEO'){
                    try{
                        var r = (typeof window.__csdTargetRate === 'number' && window.__csdTargetRate > 0) ? window.__csdTargetRate : 2;
                        if(video.getAttribute('data-csd-no-accel') === '1') r = 1;
                        video.playbackRate = r;
                    }catch(e){}
                }
            }, true);
        })()";

        /// <summary>
        /// 阶段 1：全景扫描 JS 脚本。
        /// 多视频场景严格保持只读；仅当主文档存在唯一单视频且允许立即起播时同步发起一次播放，避免并发暂停竞态。
        /// </summary>
        private static string BuildScanScript(bool openPreview, bool wakeLazyVideos, bool playSingleImmediate, double targetRate)
        {
            string rateStr = targetRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return @"(function(){
                var openPreview = " + (openPreview ? "true" : "false") + @";
                var wakeLazyVideos = " + (wakeLazyVideos ? "true" : "false") + @";
                var playSingleImmediate = " + (playSingleImmediate ? "true" : "false") + @";
                var targetRate = " + rateStr + @";
                function clean(s){return String(s||'').replace(/\s+/g,' ').trim();}
                function isVisible(el){
                    if(!el||!el.isConnected)return false;
                    var st=el.ownerDocument.defaultView.getComputedStyle(el);
                    return st.display!=='none'&&st.visibility!=='hidden'&&el.getClientRects().length>0;
                }
                var docs=[];
                function collectDocs(d,depth){
                    if(!d||depth>5||docs.indexOf(d)>=0)return;
                    docs.push(d);
                    try{
                        d.querySelectorAll('iframe').forEach(function(f){
                            try{if(f.contentDocument)collectDocs(f.contentDocument,depth+1);}catch(e){}
                        });
                    }catch(e){}
                }
                collectDocs(document,0);

                // 1. 检测登录过期或身份核验/人脸识别/验证码拦截
                var href=location.href||'';
                var guardBlocked=false;
                var guardReason='';
                if(/passport2\.chaoxing\.com|\/login/i.test(href)){
                    guardBlocked=true;
                    guardReason='登录状态已过期，请重新登录。';
                }
                if(!guardBlocked){
                    for(var i=0;i<docs.length;i++){
                        var doc=docs[i];
                        var verifyEl=doc.querySelector('#validate, .verify-wrap, .face-recognition, .captcha-modal, [data-guard-block=""true""]');
                        if(verifyEl&&isVisible(verifyEl)){
                            guardBlocked=true;
                            guardReason='检测到身份核验或验证码弹窗，请人工完成验证后再继续。';
                            break;
                        }
                        var bodyText=clean(doc.body?doc.body.innerText:'');
                        if(/请完成安全验证|人脸识别验证|拖动滑块完成拼图|登录超时/.test(bodyText)){
                            guardBlocked=true;
                            guardReason='页面提示需要安全验证或重新登录，已停在原页。';
                            break;
                        }
                    }
                }

                // 2. 识别当前章节名称、全部可见页签与当前步骤页签
                var activeNode=document.querySelector('#coursetree .posCatalog_active .posCatalog_name, .posCatalog_active .posCatalog_name, .posCatalog_active, .chapter-item.active');
                var chapterTitle=activeNode?clean(activeNode.getAttribute('title')||activeNode.innerText):clean(document.title);

                var dctTabs=Array.from(document.querySelectorAll('[id^=""dct""]')).filter(function(t){
                    return /^dct\d+$/.test(t.id) && isVisible(t);
                });
                var rawTabs=dctTabs.length>0?dctTabs:Array.from(document.querySelectorAll('.prev_white, .tabtags span, .tabtags [role=""tab""]')).filter(isVisible);
                var tabs=[];
                var stepTabTitle='';
                for(var ti=0;ti<rawTabs.length;ti++){
                    var tEl=rawTabs[ti];
                    var tTitle=clean(tEl.getAttribute('title')||tEl.getAttribute('aria-label')||tEl.innerText);
                    var tActive=tEl.classList.contains('active')||tEl.getAttribute('aria-selected')==='true'||tEl.classList.contains('currents');
                    if(tActive && !stepTabTitle) stepTabTitle=tTitle;
                    tabs.push({
                        index: ti,
                        id: tEl.id||'',
                        title: tTitle,
                        isActive: tActive,
                        isQuizTab: /(?:测验|测试题|考试|作业|随堂练)/.test(tTitle),
                        isDiscussionTab: /(?:讨论|话题|答疑|互评)/.test(tTitle),
                        isVideoTab: /视频/.test(tTitle) && !/(?:测验|测试题|考试|作业|讨论)/.test(tTitle)
                    });
                }
                if(!stepTabTitle){
                    var prevTitleEl=document.querySelector('.tabtags .active, .tabtags [aria-selected=""true""]')||document.querySelector('.prev_title');
                    stepTabTitle=prevTitleEl?clean(prevTitleEl.getAttribute('title')||prevTitleEl.innerText):'';
                }

                // 辅助函数：判定单个任务点容器是否已完成 / 不可加速
                function isContainerFinished(ct){
                    if(!ct)return false;
                    if(ct.classList.contains('ans-job-finished')||ct.getAttribute('data-job-finished')==='true') return true;
                    if(ct.querySelector('.ans-job-finished, .icon_Completed, .job-status-completed, [data-job-finished=""true""]')) return true;
                    var icons=Array.from(ct.querySelectorAll('.ans-job-icon, .task-status'));
                    for(var k=0;k<icons.length;k++){
                        var jt=clean(icons[k].getAttribute('title')||icons[k].getAttribute('aria-label')||icons[k].innerText);
                        if(jt.indexOf('已完成')>=0||jt.indexOf('任务点已完成')>=0) return true;
                    }
                    return false;
                }
                function hasContainerJobMarker(ct){
                    if(!ct)return false;
                    if(ct.hasAttribute('data-jobid') || ct.querySelector('.ans-job-icon, .ans-job-finished, .task-status, [data-jobid]')) return true;
                    var txt=clean(ct.innerText);
                    return /任务点/.test(txt);
                }
                function isContainerNoAccel(ct, doc){
                    var re=/当前视频不可加速|不可加速|禁止倍速|不支持倍速|不可快进/;
                    var t1=ct?clean(ct.innerText):'';
                    if(re.test(t1)) return true;
                    if(ct && ct.previousElementSibling && !ct.previousElementSibling.classList.contains('ans-attach-ct') && re.test(clean(ct.previousElementSibling.innerText))) return true;
                    var t2=doc&&doc.body?clean(doc.body.innerText):'';
                    return re.test(t2);
                }
                var pageHasNoAccelHint=docs.some(function(doc){
                    var t=doc&&doc.body?clean(doc.body.innerText):'';
                    return /当前视频不可加速|不可加速|禁止倍速|不支持倍速/.test(t);
                });
                function findOwnerContainer(el){
                    var cur=el;
                    while(cur){
                        var ct=cur.closest?cur.closest('.ans-attach-ct, [data-job-container]'):null;
                        if(ct) return ct;
                        var doc=cur.ownerDocument;
                        var win=doc?doc.defaultView:null;
                        if(!win || win===window || !win.frameElement) break;
                        cur=win.frameElement;
                    }
                    return null;
                }

                // 3. 统计当前文档链路中的视频任务点容器（支持懒加载视频计数与唤醒）
                var totalVideoJobs=0;
                var finishedVideoJobs=0;
                for(var di=0;di<docs.length;di++){
                    var d=docs[di];
                    var cts=Array.from(d.querySelectorAll('.ans-attach-ct'));
                    for(var ci=0;ci<cts.length;ci++){
                        var ct=cts[ci];
                        var hasVidEl=Boolean(ct.querySelector('video, iframe[src*=""video"" i], [data-type=""video"" i], .ans-video'));
                        if(!hasVidEl) continue;
                        if(!hasContainerJobMarker(ct)) continue;
                        totalVideoJobs++;
                        var ctDone=isContainerFinished(ct);
                        if(ctDone){
                            finishedVideoJobs++;
                        } else if(wakeLazyVideos && !ct.querySelector('video')){
                            var lazyFrame=ct.querySelector('iframe[src*=""video"" i]');
                            if(lazyFrame && !lazyFrame.hasAttribute('data-csd-woken')){
                                lazyFrame.setAttribute('data-csd-woken','1');
                                try{lazyFrame.scrollIntoView({block:'center',behavior:'instant'});}catch(e){}
                                try{
                                    if(lazyFrame.contentDocument){
                                        var bigBtn=lazyFrame.contentDocument.querySelector('.vjs-big-play-button');
                                        if(bigBtn && isVisible(bigBtn)) bigBtn.click();
                                    }
                                }catch(e){}
                            }
                        }
                    }
                }

                // 4. 收集所有可访问的 <video> 元素及其各自所属任务点状态
                var videos=[];
                var videoElements=[];
                function scanVideos(d,depth){
                    if(!d||depth>5)return;
                    try{
                        d.querySelectorAll('video').forEach(function(v){
                            var vid=v.getAttribute('data-csd-vid');
                            if(!vid){
                                vid='v_'+Date.now()+'_'+Math.random().toString(36).slice(2,8);
                                v.setAttribute('data-csd-vid',vid);
                            }
                            var ct=findOwnerContainer(v);
                            var hasJob=hasContainerJobMarker(ct);
                            var jobDone=hasJob?isContainerFinished(ct):false;
                            var noAccel=isContainerNoAccel(ct, v.ownerDocument);
                            if(noAccel) v.setAttribute('data-csd-no-accel','1');
                            else v.removeAttribute('data-csd-no-accel');
                            videoElements.push(v);
                            videos.push({
                                vid: vid,
                                hasJobMarker: hasJob,
                                jobFinished: jobDone,
                                cannotAccelerate: noAccel,
                                paused: Boolean(v.paused),
                                ended: Boolean(v.ended),
                                currentTime: Number(v.currentTime||0),
                                duration: Number(v.duration||0),
                                readyState: Number(v.readyState||0),
                                playbackRate: Number(v.playbackRate||1),
                                immediatePlayed: false
                            });
                        });
                        d.querySelectorAll('iframe').forEach(function(f){
                            try{if(f.contentDocument)scanVideos(f.contentDocument,depth+1);}catch(e){}
                        });
                    }catch(e){}
                }
                scanVideos(document,0);

                // 仅当只有一个视频且无更多视频任务点时同步立即起播，防止多视频抢播并兼顾暂停竞态
                if(playSingleImmediate && !guardBlocked && videos.length===1 && totalVideoJobs<=1){
                    var sv=videoElements[0];
                    var sm=videos[0];
                    if(!sm.ended && !sm.jobFinished && sv.paused){
                        sv.removeAttribute('data-csd-paused');
                        var sr=sm.cannotAccelerate?1:targetRate;
                        window.__csdTargetRate=sr;
                        try{if(Math.abs((sv.playbackRate||1)-sr)>0.01) sv.playbackRate=sr;}catch(e){}
                        try{
                            var sp=sv.play();
                            if(sp&&typeof sp.catch==='function'){
                                sp.catch(function(err){
                                    if(!err || err.name!=='NotAllowedError' || sv.hasAttribute('data-csd-paused')) return;
                                    try{sv.muted=true;sv.play().catch(function(){});}catch(e2){}
                                });
                            }
                        }catch(e){}
                        sm.immediatePlayed=true;
                        sm.paused=Boolean(sv.paused);
                    }
                }

                // 5. 附件视频预览入口（仅在未发现普通视频时处理）
                var previewLinks=docs.filter(function(doc){
                    if(!/(^|\.)chaoxing\.com$/i.test(doc.location.hostname) ||
                        doc.location.pathname!=='/ananas/modules/video/index-video-pc.html') return false;
                    for(var view=doc.defaultView;view!==window;view=view.parent){
                        if(!isVisible(view.frameElement)) return false;
                    }
                    return true;
                }).map(function(doc){return doc.querySelector('a#render');}).filter(function(link){
                    return isVisible(link) && (clean(link.getAttribute('title'))==='视频预览' ||
                        clean(link.getAttribute('aria-label'))==='视频预览');
                });
                if(openPreview && window===window.top && !guardBlocked && videos.length===0 && previewLinks.length===1){
                    var link=previewLinks[0];
                    if(!link.ownerDocument.documentElement.hasAttribute('data-csd-preview-opened')){
                        link.ownerDocument.documentElement.setAttribute('data-csd-preview-opened','');
                        link.click();
                    }
                }

                var hasQuizContent=docs.some(function(doc){
                    return Array.from(doc.querySelectorAll('.singleQuesId, .TiMu, form.answer-box, input[type=""radio""], input[type=""checkbox""]')).some(isVisible);
                });
                var hasPendingVideoElement=videos.length===0 && (previewLinks.length>0 ||
                    docs.some(function(doc){
                        return Array.from(doc.querySelectorAll('iframe[src*=""video"" i], [data-type=""video"" i]')).some(isVisible);
                    }));
                var isQuizOrDiscussionPage=/测验|测试题|考试|作业|随堂练|讨论|话题|答疑|互评/.test(stepTabTitle) ||
                    /测验|测试题|考试|作业|讨论/.test(chapterTitle) ||
                    hasQuizContent ||
                    docs.some(function(doc){
                        return Array.from(doc.querySelectorAll('.discussion, .topic-list, .work-content')).some(isVisible);
                    });
                var hasVideoOrQuiz=videos.length===0 && (hasPendingVideoElement ||
                    /视频|测验|考试|作业|讨论/.test(stepTabTitle) ||
                    /测验|考试|作业/.test(chapterTitle) ||
                    hasQuizContent);

                function isNextButton(el){
                    return isVisible(el) && !el.disabled && el.getAttribute('aria-disabled')!=='true' &&
                        /^下一[节章]$/.test(clean(el.innerText||el.value||el.getAttribute('aria-label')));
                }
                var readingTab=/^(?:\d+\s*)?(?:教材|课件|图文|阅读|资料|讲义|文档|PPT)$/i.test(stepTabTitle);
                var allTabEls=Array.from(document.querySelectorAll('.prev_white, .tabtags span, .tabtags [role=""tab""]'));
                var readingPreview=/\/mycourse\/studentstudy(?:\.html)?\/?$/i.test(location.pathname) && docs.some(function(doc){
                    if(doc===document || doc.readyState!=='complete' ||
                        !/\/knowledge\/cards(?:\.html)?\/?$/i.test(doc.location.pathname) ||
                        !isVisible(doc.defaultView.frameElement)) return false;
                    var content=doc.querySelector('#pageDiv');
                    if(!isVisible(content)) return false;
                    var title=clean(doc.title);
                    if(/^(教材|导读)$/.test(title)) return true;
                    if(title || !clean(content.innerText) || content.querySelector('iframe,video,audio,object,embed,form,input,textarea,button,.ans-attach-ct,[data-type]'))
                        return false;
                    var cardIndex=new URLSearchParams(doc.location.search).get('num');
                    if(!/^\d+$/.test(cardIndex || '')) return false;
                    var currentTabId='dct'+(Number(cardIndex)+1);
                    var cardTabs=Array.from(document.querySelectorAll('[id^=""dct""]')).filter(function(tab){
                        return /^dct\d+$/.test(tab.id) && isVisible(tab);
                    });
                    if(cardTabs.length===0)
                        return cardIndex==='0' && allTabEls.every(function(tab){return !isVisible(tab);}) &&
                            isNextButton(document.querySelector('#prevNextFocusNext'));
                    return cardTabs.some(function(tab){return tab.id===currentTabId;}) && cardTabs.every(function(tab){
                        var label=clean(tab.getAttribute('title') || tab.getAttribute('aria-label') || tab.innerText);
                        return /^(?:\d+\s*)?(?:教材|导读|课件|图文|阅读|资料|讲义|文档|PPT)$/i.test(label) ||
                            (tab.id===currentTabId && /^\d*$/.test(label));
                    });
                });
                var nextButton=[];
                if(document.readyState==='complete' && !guardBlocked && !hasVideoOrQuiz && videos.length===0 && (readingTab || readingPreview))
                    nextButton=Array.from(document.querySelectorAll('#prevNextFocusNext, #right1, .nextChapter, button, a, [role=""button""]')).filter(isNextButton);
                var canAdvanceReading=nextButton.length===1;

                // 6. 页面级与章节级任务完成状态（兜底用于无任务点标记的传统单视频页面/预览窗口）
                var jobFinished=false;
                for(var dIdx=0;dIdx<docs.length;dIdx++){
                    var cd=docs[dIdx];
                    if(cd.querySelector('.ans-job-finished, .icon_Completed, .job-status-completed, [data-job-finished=""true""]')){
                        jobFinished=true;
                        break;
                    }
                    var jobIcons=Array.from(cd.querySelectorAll('.ans-job-icon, .task-status'));
                    for(var j=0;j<jobIcons.length;j++){
                        var jt=clean(jobIcons[j].getAttribute('title')||jobIcons[j].innerText);
                        if(jt.indexOf('已完成')>=0||jt.indexOf('任务点已完成')>=0){
                            jobFinished=true;
                            break;
                        }
                    }
                    if(jobFinished)break;
                }
                var chapterFinished=false;
                if(activeNode){
                    var activeLi=activeNode.closest('.posCatalog_select, .chapter-item')||activeNode;
                    if(activeLi.querySelector('.icon_Completed, .ans-job-finished') || activeLi.getAttribute('data-job-finished')==='true'){
                        chapterFinished=true;
                        jobFinished=true;
                    }
                }

                return JSON.stringify({
                    guardBlocked: guardBlocked,
                    guardReason: guardReason,
                    chapterTitle: chapterTitle,
                    stepTabTitle: stepTabTitle,
                    tabs: tabs,
                    hasVideoOrQuiz: hasVideoOrQuiz,
                    hasQuizContent: hasQuizContent,
                    hasPendingVideoElement: hasPendingVideoElement,
                    isQuizOrDiscussionPage: isQuizOrDiscussionPage,
                    hasVideoPreview: previewLinks.length>0,
                    chapterFinished: chapterFinished,
                    canAdvanceReading: canAdvanceReading,
                    totalVideoJobs: totalVideoJobs,
                    finishedVideoJobs: finishedVideoJobs,
                    pageHasNoAccelHint: pageHasNoAccelHint,
                    videos: videos,
                    jobFinished: jobFinished
                });
            })()";
        }

        /// <summary>
        /// 阶段 2：仅对指定 vid 的视频执行滚动定位（仅切换时）、绿色高亮角标、设置倍速并播放，同时确保同文档其他视频暂停。
        /// </summary>
        private static string BuildPlayVideoScript(string targetVid, double targetRate, bool forceKick = false, bool shouldScroll = true, string badgeText = "")
        {
            string vidJson = new JavaScriptSerializer().Serialize(targetVid ?? "");
            string badgeJson = new JavaScriptSerializer().Serialize(badgeText ?? "");
            string rateStr = targetRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return @"(function(){
                var targetVid=" + vidJson + @";
                var targetRate=" + rateStr + @";
                var forceKick=" + (forceKick ? "true" : "false") + @";
                var shouldScroll=" + (shouldScroll ? "true" : "false") + @";
                var badgeText=" + badgeJson + @";
                window.__csdTargetRate = targetRate;
                function isVisible(el){
                    if(!el||!el.isConnected)return false;
                    var st=el.ownerDocument.defaultView.getComputedStyle(el);
                    return st.display!=='none'&&st.visibility!=='hidden'&&el.getClientRects().length>0;
                }
                var target=null;
                function clearMarks(d){
                    try{
                        d.querySelectorAll('[data-csd-badge]').forEach(function(b){if(b.parentNode)b.parentNode.removeChild(b);});
                        d.querySelectorAll('[data-csd-highlight]').forEach(function(h){h.style.outline='';h.removeAttribute('data-csd-highlight');});
                    }catch(e){}
                }
                function scan(d,depth){
                    if(!d||depth>5)return;
                    clearMarks(d);
                    try{
                        d.querySelectorAll('video').forEach(function(v){
                            var vid=v.getAttribute('data-csd-vid')||'';
                            if(!target && (vid===targetVid || !targetVid)){
                                target=v;
                            } else if(v!==target){
                                try{v.pause();}catch(e){}
                            }
                        });
                        d.querySelectorAll('iframe').forEach(function(f){try{if(f.contentDocument)scan(f.contentDocument,depth+1);}catch(e){}});
                    }catch(e){}
                }
                scan(document,0);
                if(!target) return JSON.stringify({found:false});

                // 仅在切换到新视频时自动滚动到可视区，播放过程中不再反复抢用户的滚动条
                if(shouldScroll){
                    try{
                        var cur=target;
                        while(cur){
                            if(cur.scrollIntoView) cur.scrollIntoView({block:'center',behavior:'instant'});
                            var win=cur.ownerDocument?cur.ownerDocument.defaultView:null;
                            if(!win || win===window || !win.frameElement) break;
                            cur=win.frameElement;
                        }
                    }catch(e){}
                }

                // 给当前正在自动播放的视频加醒目绿色高亮框和角标，方便一眼识别
                try{
                    var box=target.parentElement||target;
                    box.setAttribute('data-csd-highlight','1');
                    box.style.outline='3px solid #22c55e';
                    box.style.outlineOffset='-3px';
                    if(badgeText){
                        var tDoc=target.ownerDocument;
                        var badge=tDoc.createElement('div');
                        badge.setAttribute('data-csd-badge','1');
                        badge.textContent=badgeText;
                        badge.style.cssText='position:fixed;top:10px;left:10px;z-index:999999;pointer-events:none;background:rgba(22,163,74,0.92);color:#fff;font-size:13px;font-weight:bold;padding:4px 10px;border-radius:4px;box-shadow:0 2px 6px rgba(0,0,0,0.3);font-family:Microsoft YaHei,sans-serif;';
                        (tDoc.body||tDoc.documentElement).appendChild(badge);
                    }
                }catch(e){}

                var ended=Boolean(target.ended);
                if(!ended){
                    try{
                        if(Math.abs((target.playbackRate||1)-targetRate)>0.01){
                            target.playbackRate=targetRate;
                        }
                    }catch(e){}
                    if(target.paused || forceKick){
                        target.removeAttribute('data-csd-paused');
                        try{
                            var p=target.play();
                            if(p&&typeof p.catch==='function'){
                                p.catch(function(error){
                                    if(!error || error.name!=='NotAllowedError' || target.hasAttribute('data-csd-paused')) return;
                                    try{target.muted=true;target.play().catch(function(){});}catch(e2){}
                                });
                            }
                        }catch(e){}
                        if(target.paused){
                            try{
                                var bigBtn=target.ownerDocument.querySelector('.vjs-big-play-button');
                                if(bigBtn && isVisible(bigBtn)) bigBtn.click();
                            }catch(e){}
                        }
                    }
                }
                return JSON.stringify({
                    found:true,
                    paused:Boolean(target.paused),
                    ended:Boolean(target.ended),
                    currentTime:Number(target.currentTime||0),
                    duration:Number(target.duration||0)
                });
            })()";
        }

        private static string BuildClickReadingNextScript()
        {
            return @"(function(){
                function clean(s){return String(s||'').replace(/\s+/g,' ').trim();}
                function isVisible(el){
                    if(!el||!el.isConnected)return false;
                    var st=el.ownerDocument.defaultView.getComputedStyle(el);
                    return st.display!=='none'&&st.visibility!=='hidden'&&el.getClientRects().length>0;
                }
                function isNextButton(el){
                    return isVisible(el) && !el.disabled && el.getAttribute('aria-disabled')!=='true' &&
                        /^下一[节章]$/.test(clean(el.innerText||el.value||el.getAttribute('aria-label')));
                }
                var btns=Array.from(document.querySelectorAll('#prevNextFocusNext, #right1, .nextChapter, button, a, [role=""button""]')).filter(isNextButton);
                if(btns.length!==1) return JSON.stringify({clickedReadingNext:false});
                btns[0].scrollIntoView({block:'end',behavior:'instant'});
                btns[0].click();
                return JSON.stringify({clickedReadingNext:true});
            })()";
        }

        private static bool GetBool(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict != null && dict.TryGetValue(key, out val) && val != null && Convert.ToBoolean(val);
        }

        private static int GetInt(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict != null && dict.TryGetValue(key, out val) && val != null ? Convert.ToInt32(val) : 0;
        }

        private static double GetDouble(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict == null || !dict.TryGetValue(key, out val) || val == null) return 0;
            double d;
            return Double.TryParse(Convert.ToString(val), out d) ? d : 0;
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict != null && dict.TryGetValue(key, out val) && val != null ? Convert.ToString(val) : "";
        }
    }
}
