// 验证默认浏览器安全设置下的整卷识别和嵌入页面来源限制。
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using XuexitongDesktop;

internal sealed class ReadSmoke : Form
{
    private readonly WebView2 browser = new WebView2 { Dock = DockStyle.Fill };
    private int exitCode = 1;

    private ReadSmoke(string fixtures)
    {
        ShowInTaskbar = false;
        WindowState = FormWindowState.Minimized;
        Controls.Add(browser);
        var timeout = new Timer { Interval = 45000 };
        timeout.Tick += delegate { timeout.Stop(); Console.Error.WriteLine("本地测试超时"); Close(); };
        Shown += async delegate
        {
            timeout.Start();
            try
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(AppPaths.BaseDir);
                var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppPaths.BaseDir, "test-profile"));
                await browser.EnsureCoreWebView2Async(environment);
                WebViewFrameRegistry.Attach(browser);
                foreach (string host in new[] { "fixture.chaoxing.com", "external.example" })
                    browser.CoreWebView2.SetVirtualHostNameToFolderMapping(host, fixtures, CoreWebView2HostResourceAccessKind.DenyCors);
                foreach (string fixture in new[] { "quiz-mixed-layout.html", "quiz-reused-card-ids.html" })
                {
                    await NavigateAsync("https://fixture.chaoxing.com/" + fixture);
                    PaperExtractionResult paper = await WebAutoAnswerer.ExtractWholePaperAsync(browser);
                    WebAutoAnswerer.ValidatePaperExtraction(paper);
                    if (paper.Questions.Count != 40 || paper.Questions[20].Id != 21 ||
                        paper.Questions[20].QuestionType != "multi_choice" || paper.Questions[30].Id != 31 ||
                        paper.Questions[30].QuestionType != "true_false" || paper.Questions[39].Id != 40)
                        throw new InvalidOperationException(fixture + " 未正确读取全部题目");
                    Console.WriteLine("PASS " + fixture + " (40 questions)");
                }
                await NavigateAsync("https://fixture.chaoxing.com/frame-guard.html");
                var frames = WebViewFrameRegistry.GetAliveFrames(browser);
                if (frames.Count != 2) throw new InvalidOperationException("未找到两个测试框架");
                int allowed = 0;
                int blocked = 0;
                foreach (var frame in frames)
                {
                    string result = await WebViewFrameRegistry.ExecuteCourseFrameScriptAsync(frame, "'allowed'");
                    if (result == "\"allowed\"") allowed++;
                    if (result == "null") blocked++;
                }
                if (allowed != 1 || blocked != 1) throw new InvalidOperationException("框架来源检查未生效");
                Console.WriteLine("PASS trusted frame allowed, external frame blocked");
                await VerifyPlaybackPauseAsync();
                await VerifyReadingAdvanceAsync();
                await VerifyVideoPreviewAsync();
                await VerifyLinkedVideoPreviewAsync(environment);
                await VerifyMultiVideoSerialAsync();
                await VerifyMultiTabCourseAsync();
                await VerifyVideoThenPptAndDiscussionAdvanceAsync();
                await VerifyUeditorFillBlankAsync();
                await VerifySkipQuizAndDiscussionPageAsync();
                exitCode = 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); }
            finally { timeout.Stop(); Close(); }
        };
    }

    private async Task VerifyPlaybackPauseAsync()
    {
        await NavigateAsync("https://fixture.chaoxing.com/frame-empty.html");
        var status = new ToolStripStatusLabel();
        var player = new CoursePlayer(browser, status, new ToolStripLabel());
        await player.PauseAsync();
        if (!status.Text.Contains("未能确认")) throw new InvalidOperationException("没有视频时不应报告已暂停");
        await browser.ExecuteScriptAsync(@"(function(){
            var video=document.createElement('video');
            document.body.appendChild(video);
            window.playCalls=0;
            video.play=function(){
                window.playCalls++;
                return new Promise(function(resolve,reject){
                    setTimeout(function(){reject(new DOMException('test','NotAllowedError'));}, 300);
                });
            };
        })()");
        Task start = player.StartOrResumeAsync();
        Task pause = player.PauseAsync();
        await Task.WhenAll(start, pause);
        await Task.Delay(450);
        string stopped = await browser.ExecuteScriptAsync("document.querySelector('video').paused && window.playCalls === 1");
        if (stopped != "true" || player.IsRunning || !status.Text.StartsWith("已暂停播放", StringComparison.Ordinal))
            throw new InvalidOperationException("暂停后旧播放请求仍在重试或状态不正确：" + stopped + " " + status.Text);
        Console.WriteLine("PASS pause wins over an in-flight play request");
    }

    private async Task VerifyReadingAdvanceAsync()
    {
        string url = "https://fixture.chaoxing.com/course-reading.html";
        var player = new CoursePlayer(browser, new ToolStripStatusLabel(), new ToolStripLabel());
        await NavigateAsync(url);
        await player.StepOnceAsync(false);
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("只读检查或首次检查不应跳节");
        CourseStepSnapshot next = await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        if (!next.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1 && window.wasScrolled") != "true")
            throw new InvalidOperationException("教材页未滚到底部并且仅点击一次下一节");

        await NavigateAsync("https://fixture.chaoxing.com/mycourse/studentstudy.html");
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("无页签教材预览需要连续两次确认");
        CourseStepSnapshot preview = await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        if (!preview.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1 && window.wasScrolled") != "true")
            throw new InvalidOperationException("无页签教材预览未滚动并点击一次下一节");

        await NavigateAsync("https://fixture.chaoxing.com/mycourse/studentstudy.html?case=intro");
        await browser.ExecuteScriptAsync("document.querySelector('iframe').contentDocument.title = '导读'");
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("导读页首次检查不应跳节");
        CourseStepSnapshot intro = await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        if (!intro.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1 && window.wasScrolled") != "true")
            throw new InvalidOperationException("导读页未滚动并点击一次下一节");

        // 模拟实机的编号页签、无标题卡片，以及相邻的导读或测验页签。
        foreach (string otherTab in new[] { "导读", "章节测验" })
        {
            await NavigateAsync("https://fixture.chaoxing.com/mycourse/studentstudy.html?case=untitled");
            await browser.ExecuteScriptAsync(@"(function(){
                var frame = document.querySelector('iframe');
                frame.contentDocument.title = '';
                document.body.insertAdjacentHTML('afterbegin',
                    '<ul><li id=""dct1"">1</li><li id=""dct2"">2 " + otherTab + @"</li></ul>');
            })()");
            await player.StepOnceAsync(true);
            if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
                throw new InvalidOperationException("无标题卡片首次检查不应跳节");
            await player.StepOnceAsync(true);
            await player.StepOnceAsync(true);
            string expected = otherTab == "导读" ? "window.nextClicks === 1 && window.wasScrolled" : "window.nextClicks === 0";
            if (await browser.ExecuteScriptAsync(expected) != "true")
                throw new InvalidOperationException("无标题卡片处理错误，另一页签为" + otherTab);
        }

        // 模拟只有一张无标题卡片、没有编号页签的真实章节。
        await NavigateAsync("https://fixture.chaoxing.com/mycourse/studentstudy.html?case=single");
        await browser.ExecuteScriptAsync("document.querySelector('iframe').contentDocument.title = ''");
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("单张正文首次检查不应翻页");
        await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks === 1 && window.wasScrolled") != "true")
            throw new InvalidOperationException("单张正文未滚动并点击一次下一节");

        await NavigateAsync(url + "?case=unknown");
        await browser.ExecuteScriptAsync("document.querySelector('.tabtags').remove()");
        await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("只有下一节按钮的未知页面不能跳节");

        await NavigateAsync(url + "?case=video");
        await browser.ExecuteScriptAsync("document.querySelector('.tabtags').insertAdjacentHTML('beforeend','<span class=\"prev_white\">2 视频</span>')");
        await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("视频尚未加载时不应跳节");

        await NavigateAsync(url + "?case=quiz");
        await browser.ExecuteScriptAsync("document.body.insertAdjacentHTML('beforeend','<div class=\"TiMu\">章节测验 <input type=\"radio\"></div>')");
        player.PauseOnQuizTab = true;
        await player.StepOnceAsync(true);
        await player.StepOnceAsync(true);
        player.PauseOnQuizTab = false;
        if (await browser.ExecuteScriptAsync("window.nextClicks") != "0")
            throw new InvalidOperationException("勾选遇测验停下时有测验不应跳节");
        Console.WriteLine("PASS reading page advances once after scrolling; video and quiz pages stay put");
    }

    // 用实际 WebView2 弹窗事件验证附件只打开一次，且不被当成纯教材跳过。
    private async Task VerifyVideoPreviewAsync()
    {
        await NavigateAsync("https://fixture.chaoxing.com/course-preview.html");
        int requests = 0;
        bool trusted = false;
        EventHandler<CoreWebView2NewWindowRequestedEventArgs> handler = delegate(object sender, CoreWebView2NewWindowRequestedEventArgs args)
        {
            args.Handled = true;
            requests++;
            trusted = CoursePlayer.IsVideoPreviewRequest(args.OriginalSourceFrameInfo == null ? null : args.OriginalSourceFrameInfo.Source, args.Uri);
        };
        browser.CoreWebView2.NewWindowRequested += handler;
        try
        {
            var player = new CoursePlayer(browser, new ToolStripStatusLabel(), new ToolStripLabel());
            await player.StepOnceAsync(false);
            if (requests != 0) throw new InvalidOperationException("只读巡检打开了视频附件");
            await player.StepOnceAsync(true);
            await player.StepOnceAsync(true);
            if (requests != 1 || !trusted || await browser.ExecuteScriptAsync("window.nextClicks") != "0")
                throw new InvalidOperationException("未从可信播放器打开一次附件，或错误触发翻页。弹窗次数：" + requests);
            Console.WriteLine("PASS video preview opens once from the trusted frame");
        }
        finally { browser.CoreWebView2.NewWindowRequested -= handler; }
    }

    // 模拟独立窗口中的播放器，验证原课程可控且结束时仍要核对平台完成状态。
    private async Task VerifyLinkedVideoPreviewAsync(CoreWebView2Environment environment)
    {
        const string mediaUrl = "https://s2.cldisk.com/sv-w2/video/test/sd.mp4";
        await NavigateAsync("https://fixture.chaoxing.com/course-preview.html");

        using (var preview = new WebView2())
        {
            Controls.Add(preview);
            await preview.EnsureCoreWebView2Async(environment);
            preview.CoreWebView2.AddWebResourceRequestedFilter(mediaUrl, CoreWebView2WebResourceContext.Document);
            preview.CoreWebView2.WebResourceRequested += delegate(object sender, CoreWebView2WebResourceRequestedEventArgs args)
            {
                byte[] markup = System.Text.Encoding.UTF8.GetBytes("<video></video>");
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(markup), 200, "OK", "Content-Type: text/html");
            };
            var ready = new TaskCompletionSource<bool>();
            preview.CoreWebView2.NavigationCompleted += delegate(object sender, CoreWebView2NavigationCompletedEventArgs args)
            {
                ready.TrySetResult(args.IsSuccess);
            };
            preview.CoreWebView2.Navigate(mediaUrl);
            if (!await ready.Task) throw new InvalidOperationException("测试预览窗口加载失败");
            await preview.ExecuteScriptAsync(@"(function(){
                var video=document.querySelector('video');
                window.mockPaused=false;
                window.mockEnded=false;
                Object.defineProperty(video,'paused',{get:function(){return window.mockPaused;}});
                Object.defineProperty(video,'ended',{get:function(){return window.mockEnded;}});
                video.pause=function(){window.mockPaused=true;};
            })()");

            var status = new ToolStripStatusLabel();
            var player = new CoursePlayer(browser, status, new ToolStripLabel());
            player.TrackVideoPreview(preview, browser.Source, new Uri(mediaUrl));
            CourseStepSnapshot playing = await player.StepOnceAsync(true);
            if (playing.VideoCount != 1 || playing.IsPaused ||
                await preview.ExecuteScriptAsync("document.querySelector('video').playbackRate") != "2")
                throw new InvalidOperationException("课程巡检没有接管预览播放");
            await player.PauseAsync();
            if (!status.Text.StartsWith("已暂停播放", StringComparison.Ordinal) ||
                await preview.ExecuteScriptAsync("window.mockPaused") != "true")
                throw new InvalidOperationException("课程暂停未传到附件播放器");
            await preview.ExecuteScriptAsync("window.mockEnded=true");
            for (int i = 0; i < 4; i++) await player.StepOnceAsync(true);
            if (!status.Text.Contains("无法确认平台任务完成") ||
                await browser.ExecuteScriptAsync("window.nextClicks") != "0")
                throw new InvalidOperationException("附件播完但平台未确认时必须留在原页");
        }
        Console.WriteLine("PASS linked preview uses 2x, pauses, and waits for platform confirmation");
    }

    // 验证同页包含 3 个视频任务点时：严格串行播放、仅第 1 个未完成时不切章、防风控原速视频保持 1x、全部完成后才切章。
    private async Task VerifyMultiVideoSerialAsync()
    {
        await NavigateAsync("https://fixture.chaoxing.com/course-multi-video.html");
        var status = new ToolStripStatusLabel();
        var player = new CoursePlayer(browser, status, new ToolStripLabel());

        // 1. 首次巡检：只播放第 1 个视频（2x），第 2、3 个必须保持暂停
        CourseStepSnapshot s1 = await player.StepOnceAsync(true);
        string check1 = await browser.ExecuteScriptAsync(@"(function(){
            var v1=document.getElementById('f1').contentDocument.getElementById('v');
            var v2=document.getElementById('f2').contentDocument.getElementById('v');
            var v3=document.getElementById('f3').contentDocument.getElementById('v');
            return !v1.paused && v1.playbackRate===2 && v2.paused && v3.paused && window.nextClicks===0;
        })()");
        if (s1.VideoCount != 3 || s1.CurrentVideoIndex != 1 || check1 != "true")
            throw new InvalidOperationException("多视频初始调度错误：" + check1 + " status=" + status.Text);

        // 2. 第 1 个视频播完但尚未变绿（未加 ans-job-finished）：不得切第 2 个，不得切章
        await browser.ExecuteScriptAsync(@"(function(){
            var v1=document.getElementById('f1').contentDocument.getElementById('v');
            v1.__mockTime=60; v1.__mockEnded=true; v1.__mockPaused=true;
        })()");
        CourseStepSnapshot sWait = await player.StepOnceAsync(true);
        string checkWait = await browser.ExecuteScriptAsync(@"(function(){
            var v2=document.getElementById('f2').contentDocument.getElementById('v');
            return v2.paused && window.nextClicks===0;
        })()");
        if (checkWait != "true" || !status.Text.Contains("等待平台确认"))
            throw new InvalidOperationException("第1个视频未确认完成不应切视频或切章：" + status.Text);

        // 3. 第 1 个视频任务点变绿：不切章，自动开始播第 2 个（因标注不可加速必须为 1x），第 3 个保持暂停
        await browser.ExecuteScriptAsync("window.finishJob('job1');");
        CourseStepSnapshot s2 = await player.StepOnceAsync(true);
        string check2 = await browser.ExecuteScriptAsync(@"(function(){
            var v2=document.getElementById('f2').contentDocument.getElementById('v');
            var v3=document.getElementById('f3').contentDocument.getElementById('v');
            return !v2.paused && v2.playbackRate===1 && v3.paused && window.nextClicks===0;
        })()");
        if (s2.CurrentVideoIndex != 2 || check2 != "true")
            throw new InvalidOperationException("第2个防风控原速视频调度失败：" + check2 + " status=" + status.Text);

        // 4. 播放途中暂停，确认所有视频全部暂停
        await player.PauseAsync();
        string checkPaused = await browser.ExecuteScriptAsync(@"(function(){
            var v1=document.getElementById('f1').contentDocument.getElementById('v');
            var v2=document.getElementById('f2').contentDocument.getElementById('v');
            var v3=document.getElementById('f3').contentDocument.getElementById('v');
            return v1.paused && v2.paused && v3.paused;
        })()");
        if (checkPaused != "true" || player.IsRunning)
            throw new InvalidOperationException("多视频暂停后仍有视频在播放");

        // 5. 第 2 个完成，自动播第 3 个（2x）
        await browser.ExecuteScriptAsync(@"(function(){
            var v2=document.getElementById('f2').contentDocument.getElementById('v');
            v2.__mockTime=60; v2.__mockEnded=true; v2.__mockPaused=true;
            window.finishJob('job2');
        })()");
        CourseStepSnapshot s3 = await player.StepOnceAsync(true);
        string check3 = await browser.ExecuteScriptAsync(@"(function(){
            var v3=document.getElementById('f3').contentDocument.getElementById('v');
            return !v3.paused && v3.playbackRate===2 && window.nextClicks===0;
        })()");
        if (s3.CurrentVideoIndex != 3 || check3 != "true")
            throw new InvalidOperationException("第3个视频调度失败：" + check3 + " status=" + status.Text);

        // 6. 第 3 个完成：全部 3 个任务点都已完成，才触发切换下一节
        await browser.ExecuteScriptAsync(@"(function(){
            var v3=document.getElementById('f3').contentDocument.getElementById('v');
            v3.__mockTime=60; v3.__mockEnded=true; v3.__mockPaused=true;
            window.finishJob('job3');
        })()");
        CourseStepSnapshot sDone = await player.StepOnceAsync(true);
        if (!sDone.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1") != "true")
            throw new InvalidOperationException("3个视频全部完成后未触发切章：" + status.Text);

        Console.WriteLine("PASS multi-video serial playback, anti-accel 1x, and final advance");
    }

    // 验证同章节多页签（1 PPT及视频资料 -> 2 （简化版） -> 3 测试题）遍历与“遇测验停下”开关。
    private async Task VerifyMultiTabCourseAsync()
    {
        // 场景 A：默认模式（PauseOnQuizTab = false），看完页签 1、2 后跳过页签 3 切换到下一章
        await NavigateAsync("https://fixture.chaoxing.com/course-multi-tab.html?mode=skip");
        var status = new ToolStripStatusLabel();
        var player = new CoursePlayer(browser, status, new ToolStripLabel());
        player.PauseOnQuizTab = false;

        await player.StepOnceAsync(true);
        await browser.ExecuteScriptAsync("window.markDone('t1v1');");
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.t1v2 && !window.t1v2.v.paused && window.visitedTabs.length === 1") != "true")
            throw new InvalidOperationException("页签1第2个视频未启动或提前切页签");

        await browser.ExecuteScriptAsync("window.markDone('t1v2');");
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("document.querySelector('#dct2').classList.contains('active')") != "true")
            throw new InvalidOperationException("页签1全部完成后未自动切换到页签2：" + status.Text);

        // 越过刚切页签的 1.8 秒防抖或等待切换生效后开始页签2视频
        await Task.Delay(1900);
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.t2v1 && !window.t2v1.v.paused") != "true")
            throw new InvalidOperationException("页签2视频未自动播放：" + status.Text);

        await browser.ExecuteScriptAsync("window.markDone('t2v1');");
        CourseStepSnapshot skipQuiz = await player.StepOnceAsync(true);
        if (!skipQuiz.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1") != "true")
            throw new InvalidOperationException("默认模式看完非测验页签后未切换下一章：" + status.Text);

        // 场景 B：开启 PauseOnQuizTab = true，看完页签 2 后自动停在页签 3（测试题）且不跳章
        await NavigateAsync("https://fixture.chaoxing.com/course-multi-tab.html?mode=pause");
        var status2 = new ToolStripStatusLabel();
        var player2 = new CoursePlayer(browser, status2, new ToolStripLabel());
        player2.PauseOnQuizTab = true;

        await player2.StepOnceAsync(true);
        await browser.ExecuteScriptAsync("window.markDone('t1v1'); window.markDone('t1v2');");
        await player2.StepOnceAsync(true);
        await Task.Delay(1900);
        await player2.StepOnceAsync(true);
        await browser.ExecuteScriptAsync("window.markDone('t2v1');");
        CourseStepSnapshot stopAtQuiz = await player2.StepOnceAsync(true);
        string checkQuizStop = await browser.ExecuteScriptAsync("document.querySelector('#dct3').classList.contains('active') && window.nextClicks === 0");
        if (checkQuizStop != "true" || stopAtQuiz.SwitchedNextChapter || player2.IsRunning)
            throw new InvalidOperationException("遇测验停下模式未正确停在测试题页签：" + status2.Text);

        Console.WriteLine("PASS multi-tab traversal and pause-on-quiz mode");
    }

    // 复刻实机 2.1 结构：1 视频讲解 -> 2 PPT（无底部按钮）-> 3 讨论 -> 4 测试题 -> 5 简化版测试题。
    private async Task VerifyVideoThenPptAndDiscussionAdvanceAsync()
    {
        await NavigateAsync("https://fixture.chaoxing.com/course-video-ppt-discussion-quiz.html");
        var status = new ToolStripStatusLabel();
        var player = new CoursePlayer(browser, status, new ToolStripLabel());
        player.PauseOnQuizTab = false;

        // 1. 先播放 1 视频讲解
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.v21 && !window.v21.v.paused") != "true")
            throw new InvalidOperationException("1 视频讲解未启动播放");

        // 2. 视频完成，自动切换到 2 PPT
        await browser.ExecuteScriptAsync("window.v21.v.__mockEnded=true; window.v21.v.__mockTime=60; window.v21.v.__mockPaused=true; window.v21.ct.classList.add('ans-job-finished'); window.v21.icon.setAttribute('title','任务点已完成');");
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("document.querySelector('#dct2').classList.contains('active')") != "true")
            throw new InvalidOperationException("看完视频未切到 2 PPT：" + status.Text);

        // 3. 越过切换防抖后在 2 PPT 执行两次确认，应跳过 3 讨论 / 4 测试题 / 5 简化版测试题，通过目录树进入 2.2
        await Task.Delay(1900);
        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks === 0") != "true")
            throw new InvalidOperationException("2 PPT 首次检查不应直接跳章");
        CourseStepSnapshot advanced = await player.StepOnceAsync(true);
        if (!advanced.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1 && window.visitedTabs.indexOf(3) < 0") != "true")
            throw new InvalidOperationException("2 PPT 未能跳过讨论/测验并切到 2.2：" + status.Text);

        Console.WriteLine("PASS video -> PPT (no bottom button) skips discussion/quiz and advances chapter");
    }

    // 验证新版学习通填空题（单空/双空 UEditor 富文本编辑器）+ 多选题混合提取、填写与读回核对全链路。
    private async Task VerifyUeditorFillBlankAsync()
    {
        await NavigateAsync("https://fixture.chaoxing.com/quiz-ueditor-fillblank.html");
        PaperExtractionResult paper = await WebAutoAnswerer.ExtractWholePaperAsync(browser);
        WebAutoAnswerer.ValidatePaperExtraction(paper);
        if (paper.Questions.Count != 6 ||
            paper.Questions[0].QuestionType != "fill_blank" || paper.Questions[0].BlankCount != 1 ||
            paper.Questions[1].BlankCount != 1 || paper.Questions[2].BlankCount != 1 ||
            paper.Questions[3].QuestionType != "fill_blank" || paper.Questions[3].BlankCount != 2 ||
            paper.Questions[4].QuestionType != "multi_choice" || paper.Questions[5].QuestionType != "multi_choice")
        {
            throw new InvalidOperationException("UEditor 填空题提取结果异常，题数：" + paper.Questions.Count);
        }

        var answers = new System.Collections.Generic.List<PaperAnswer>
        {
            new PaperAnswer { Id = 1, Type = "fill_blank", Blanks = new System.Collections.Generic.List<string> { "张三丰" } },
            new PaperAnswer { Id = 2, Type = "fill_blank", Blanks = new System.Collections.Generic.List<string> { "明" } },
            new PaperAnswer { Id = 3, Type = "fill_blank", Blanks = new System.Collections.Generic.List<string> { "武当山武术协会" } },
            new PaperAnswer { Id = 4, Type = "fill_blank", Blanks = new System.Collections.Generic.List<string> { "2006", "太极拳" } },
            new PaperAnswer { Id = 5, Type = "multi_choice", Choices = new System.Collections.Generic.List<string> { "A", "B", "C" } },
            new PaperAnswer { Id = 6, Type = "multi_choice", Choices = new System.Collections.Generic.List<string> { "A", "B", "C" } }
        };
        var answerMap = WebAutoAnswerer.ValidateAiAnswers(paper, answers);
        await WebAutoAnswerer.FillPaperAnswersAsync(browser, paper, answerMap);
        await WebAutoAnswerer.VerifyPaperReadBackAsync(browser, paper, answerMap);

        string ueCheck = await browser.ExecuteScriptAsync(
            "window.ueCalls['answerEditor1']===1 && window.ueCalls['answerEditor4_1']===1 && window.ueCalls['answerEditor4_2']===1 && " +
            "document.getElementById('ueditor_3').contentDocument.body.innerText.trim()==='2006' && " +
            "document.getElementById('ueditor_4').contentDocument.body.innerText.trim()==='太极拳'");
        if (ueCheck != "true")
            throw new InvalidOperationException("UEditor 填空题写入后 DOM/实例状态校验失败：" + ueCheck);

        Console.WriteLine("PASS UEditor single/multi-blank fill-in and multi-choice full roundtrip");
    }

    // 验证通宵挂机模式：遇到纯测验或纯讨论页面自动跳过切入下一节；若同节还有未看视频页签则优先去看视频。
    private async Task VerifySkipQuizAndDiscussionPageAsync()
    {
        // 1. 纯测试题章节（无视频）：两次确认后自动跳过切到下一章
        await NavigateAsync("https://fixture.chaoxing.com/course-video-ppt-discussion-quiz.html?case=quiz_only");
        await browser.ExecuteScriptAsync("window.switchTab(4); document.querySelector('#dct1').style.display='none'; document.querySelector('#dct2').style.display='none';");
        var status = new ToolStripStatusLabel();
        var player = new CoursePlayer(browser, status, new ToolStripLabel());
        player.PauseOnQuizTab = false;

        await player.StepOnceAsync(true);
        if (await browser.ExecuteScriptAsync("window.nextClicks === 0") != "true")
            throw new InvalidOperationException("测试题首次检查不应立刻跳章");
        CourseStepSnapshot skippedQuiz = await player.StepOnceAsync(true);
        if (!skippedQuiz.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1") != "true")
            throw new InvalidOperationException("默认挂机模式未自动跳过纯测试题章节：" + status.Text);

        // 2. 纯讨论页面（无视频）：两次确认后自动跳过切到下一章
        await NavigateAsync("https://fixture.chaoxing.com/course-video-ppt-discussion-quiz.html?case=disc_only");
        await browser.ExecuteScriptAsync("window.switchTab(3); document.querySelector('#dct1').style.display='none'; document.querySelector('#dct2').style.display='none';");
        var status2 = new ToolStripStatusLabel();
        var player2 = new CoursePlayer(browser, status2, new ToolStripLabel());
        player2.PauseOnQuizTab = false;

        await player2.StepOnceAsync(true);
        CourseStepSnapshot skippedDisc = await player2.StepOnceAsync(true);
        if (!skippedDisc.SwitchedNextChapter || await browser.ExecuteScriptAsync("window.nextClicks === 1") != "true")
            throw new InvalidOperationException("默认挂机模式未自动跳过纯讨论章节：" + status2.Text);

        // 3. 当前在 3 讨论页签，但同节还有未看过的 1 视频讲解页签 -> 优先切去看视频，不能跳过本节
        await NavigateAsync("https://fixture.chaoxing.com/course-video-ppt-discussion-quiz.html?case=disc_with_video");
        await browser.ExecuteScriptAsync("window.switchTab(3);");
        var status3 = new ToolStripStatusLabel();
        var player3 = new CoursePlayer(browser, status3, new ToolStripLabel());
        CourseStepSnapshot backToVideo = await player3.StepOnceAsync(true);
        if (!backToVideo.SwitchedToVideoTab || await browser.ExecuteScriptAsync("document.querySelector('#dct1').classList.contains('active') && window.nextClicks === 0") != "true")
            throw new InvalidOperationException("同节存在未看视频页签时不应跳过本节：" + status3.Text);

        Console.WriteLine("PASS auto-skip quiz & discussion pages while prioritizing unvisited video tabs");
    }

    private async Task NavigateAsync(string url)
    {
        var complete = new TaskCompletionSource<bool>();
        EventHandler<CoreWebView2NavigationCompletedEventArgs> handler = delegate(object sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            complete.TrySetResult(args.IsSuccess);
        };
        browser.CoreWebView2.NavigationCompleted += handler;
        try
        {
            browser.CoreWebView2.Navigate(url);
            if (!await complete.Task) throw new InvalidOperationException("本地测试页打开失败");
        }
        finally { browser.CoreWebView2.NavigationCompleted -= handler; }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        using (var runner = new ReadSmoke(args[0]))
        {
            Application.Run(runner);
            return runner.exitCode;
        }
    }
}
