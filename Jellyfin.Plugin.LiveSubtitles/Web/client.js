/*
 * Live Subtitles: adds "Live Subtitles" to the video player's subtitle menu, where the administrator allows it, and shows them
 * over the video. The server makes them from the sound.
 */
(function () {
    'use strict';
    if (window.__liveSubtitles) return;
    window.__liveSubtitles = true;

    function api() { return window.ApiClient; }

    function call(type, path, body) {
        var options = { type: type, url: api().getUrl('LiveSubtitles/' + path), dataType: 'json' };
        if (body) {
            options.data = JSON.stringify(body);
            options.contentType = 'application/json';
        }
        return api().ajax(options);
    }

    function el(tag, className, text) {
        var e = document.createElement(tag);
        if (className) e.className = className;
        if (text) e.textContent = text;
        return e;
    }

    function addStyle() {
        if (document.getElementById('lsub-style')) return;
        var style = el('style');
        style.id = 'lsub-style';
        style.textContent = [
            '.lsub-panel{display:flex;flex-direction:column;gap:.7em;margin:.4em 0 1em}',
            '.lsub-panel p{margin:0;line-height:1.4}',
            '.lsub-buttons{display:flex;flex-wrap:wrap;gap:.6em}',
            '.lsub-buttons button{margin:0}',
            '.lsub-status{display:flex;align-items:center;gap:.6em;min-height:1.4em}',
            '.lsub-status:empty{display:none}',
            '.lsub-spin{flex:none;width:1em;height:1em;border:.18em solid currentColor;border-right-color:transparent;border-radius:50%;animation:lsub-spin 1s linear infinite}',
            '@keyframes lsub-spin{to{transform:rotate(360deg)}}',
            '.lsub-back{position:fixed;inset:0;z-index:1200;display:flex;align-items:center;justify-content:center;padding:1em;background:rgba(0,0,0,.65)}',
            '.lsub-dialog{width:100%;max-width:30em;max-height:90vh;overflow:auto;box-sizing:border-box;padding:1.4em;border-radius:1em;background:#202020;color:#fff}',
            '.lsub-dialog h2{margin:0 0 .6em}',
            '.lsub-note{position:fixed;z-index:1200;top:max(4.6em,calc(env(safe-area-inset-top) + 4.6em));left:50%;transform:translateX(-50%);box-sizing:border-box;width:max-content;max-width:min(34em,calc(100vw - 2em));display:flex;align-items:center;gap:.9em;padding:.7em 1.1em;border-radius:1em;background:rgba(20,20,20,.88);color:#fff;line-height:1.35}',
            '.lsub-note button{flex:none;margin:0;padding:.45em .9em;border:0;border-radius:.6em;background:rgba(255,255,255,.18);color:inherit;font:inherit;cursor:pointer}',
            '.lsub-note button:hover,.lsub-note button:focus-visible{background:rgba(255,255,255,.32)}',
            '.lsub-note [hidden]{display:none}',
            '.lsub-heard{position:fixed;left:0;right:0;bottom:0;display:flex;flex-direction:column;align-items:center;font-size:170%;text-align:center;pointer-events:none;padding-bottom:env(safe-area-inset-bottom)}',
            '.lsub-heard div{max-width:min(70%,24em);padding:.05em .4em;margin-bottom:1.35em;white-space:pre-line;color:#fff;text-shadow:#000 0 0 .3em;line-height:1.35;background:rgba(0,0,0,.6);border-radius:.2em}',
            '@media (max-width:40em){.lsub-heard{font-size:105%}.lsub-heard div{max-width:94%}}'
        ].join('\n');
        document.head.appendChild(style);
    }

    // Jellyfin places its menu before the option is added, so it can reach below the screen then.
    function keepOnScreen(sheet) {
        var top = parseFloat(sheet.style.top);
        var below = top + sheet.offsetHeight - window.innerHeight + 10; // its rectangle is still growing
        if (below > 0 && top > 0) sheet.style.top = Math.max(0, top - below) + 'px';
    }

    // --- The video player ---

    var playback = null;
    var subtitleMenu = 0; // when the player's subtitle button was pressed

    // Jellyfin's own playback manager isn't on the page for others, so ask its module loader for it.
    function manager() {
        if (playback) return playback;
        var load = null;
        try {
            (window.webpackChunk = window.webpackChunk || []).push([['live-subtitles'], {}, function (r) { load = r; }]);
            if (!load || !load.m) return null;
            Object.keys(load.m).some(function (id) {
                if (!/\.setSubtitleStreamIndex\s*=/.test(Function.prototype.toString.call(load.m[id]))) return false;
                var parts = load(id);
                playback = Object.keys(parts).map(function (k) { return parts[k]; }).find(function (v) {
                    return v && typeof v.setSubtitleStreamIndex === 'function' && typeof v.currentMediaSource === 'function';
                }) || null;
                return !!playback;
            });
        } catch (e) {
            console.warn('Live Subtitles: the player can\'t be reached', e);
        }
        return playback;
    }

    // What is playing in this browser: the item, its file and the chosen subtitles.
    function playing() {
        var m = manager();
        try {
            var player = m && m.getCurrentPlayer();
            if (!player || !m.isPlayingLocally(['Video'], player)) return null;
            var item = m.currentItem(player);
            var source = m.currentMediaSource(player);
            return item && item.Id && source ? { player: player, id: item.Id, type: item.Type, source: source, subtitle: m.getSubtitleStreamIndex(player) } : null;
        } catch (e) {
            return null;
        }
    }

    function note() {
        addStyle();
        document.querySelectorAll('.lsub-note').forEach(function (n) { n.remove(); });
        var root = el('div', 'lsub-note');
        var text = el('div', 'lsub-status');
        text.setAttribute('role', 'status');
        var close = el('button', '', 'Close');
        close.type = 'button';
        root.append(text, close);
        var timer = 0;
        function shut() {
            clearTimeout(timer);
            window.removeEventListener('hashchange', shut);
            root.remove();
        }
        close.addEventListener('click', shut);
        window.addEventListener('hashchange', shut);
        // Otherwise the player also takes these keys, and pauses.
        root.addEventListener('keydown', function (event) { if (event.key === 'Enter' || event.key === ' ') event.stopPropagation(); });
        document.body.append(root);
        return {
            shut: shut,
            say: function (message, working, seconds) {
                clearTimeout(timer);
                text.textContent = '';
                if (working) text.append(el('span', 'lsub-spin'));
                text.append(el('span', '', message));
                if (seconds) timer = setTimeout(shut, seconds * 1000);
            }
        };
    }

    // A copy of a line of Jellyfin's menu, with another name and icon. It keeps the number of the chosen subtitles, so for
    // Jellyfin pressing it changes nothing and closes the menu.
    function menuEntry(like, name, icon, pressed) {
        var entry = like.cloneNode(true);
        entry.removeAttribute('autofocus');
        var picture = entry.querySelector('.actionsheetMenuItemIcon');
        if (picture) {
            picture.className = picture.className.replace(/\bcheck\b/, '').trim() + ' ' + icon;
            picture.style.visibility = 'visible';
        }
        var text = entry.querySelector('.actionSheetItemText');
        if (!text) return null;
        text.textContent = name;
        entry.addEventListener('click', function () { setTimeout(pressed, 350); });
        return entry;
    }

    // The line for the track that apps with a player of their own get. Some TV apps have that, and show this page too.
    function drawnTrack(sheet, now) {
        var track = (now.source.MediaStreams || []).find(function (s) { return s.Type === 'Subtitle' && s.IsExternal && /^Live Subtitles( in [^(]+)? \(/.test(s.Title || ''); });
        return track ? sheet.querySelector('.actionSheetMenuItem[data-id="' + track.Index + '"]') : null;
    }

    function extendSubtitleMenu(sheet) {
        if (sheet.dataset.livesubs || Date.now() - subtitleMenu > 5000) return;
        var now = playing();
        subtitleMenu = 0;
        if (!now) return;
        var number = now.subtitle === null || now.subtitle === undefined ? -1 : now.subtitle;
        var chosen = sheet.querySelector('.actionSheetMenuItem[data-id="' + number + '"]');
        if (!chosen) return; // some other menu
        sheet.dataset.livesubs = '1';
        var track = drawnTrack(sheet, now);
        if (track === chosen) return; // on already, drawn into the picture by the server
        if (track && mayListen(now)) track.remove(); // this page can do it without converting the video
        addListenEntry(sheet, chosen, now);
    }

    // --- The subtitles ---

    var offered = null; // where the administrator allows them
    var askedAt = 0;
    var missing = { of: null, is: false, at: 0 }; // whether what is playing has no subtitles in the person's language
    var heard = null; // the ones being shown

    function isLive(now) { return now.type === 'TvChannel' || !!now.source.LiveStreamId; }

    function mayListen(now) {
        if (!offered) return false;
        if (isLive(now)) return offered.LiveTv;
        return offered.Videos && (!!heard || (missing.of === showing(now) && missing.is));
    }

    // Real subtitles are better, so these are only offered when there are none in the language the person wants.
    function findMissing(now) {
        if (isLive(now) || !manager()) return;
        var of = showing(now);
        if (missing.of === of || Date.now() - missing.at < 1000) return;
        missing.at = Date.now();
        var sound = playback.getAudioStreamIndex(now.player);
        call('GET', 'Missing/' + now.id + '?source=' + encodeURIComponent(now.source.Id || '') + (sound >= 0 ? '&audio=' + sound : '')).then(function (result) {
            missing.of = of;
            missing.is = result.Missing;
            missing.into = result.Into;
        }, function () { missing.at = Date.now() + 9000; });
    }

    function addListenEntry(sheet, chosen, now) {
        if (!mayListen(now)) return;
        var on = !!heard;
        // Choosing anything else, also "Off", ends them.
        sheet.querySelectorAll('.actionSheetMenuItem').forEach(function (other) {
            if (/^-?\d+$/.test(other.dataset.id || '') && !other.classList.contains('stf-sync')) other.addEventListener('click', function () { stopHeard(); });
        });
        var entry = menuEntry(chosen, 'Live Subtitles', on ? 'check' : 'hearing', function () {
            if (heard) return;
            if (isLive(now)) startHeard();
            else warn(startHeard, missing.of === showing(now) ? missing.into : null);
        });
        if (!entry) return;
        entry.classList.add('lsub-listen');
        if (on) {
            var mark = chosen.querySelector('.actionsheetMenuItemIcon');
            if (mark) mark.style.visibility = 'hidden';
        }
        chosen.parentElement.append(entry);
        keepOnScreen(sheet);
    }

    function warn(go, into) {
        addStyle();
        var before = document.activeElement;
        var back = el('div', 'lsub-back');
        var dialog = el('div', 'lsub-dialog');
        dialog.setAttribute('role', 'alertdialog');
        dialog.setAttribute('aria-modal', 'true');
        dialog.setAttribute('aria-labelledby', 'lsub-title');
        dialog.setAttribute('aria-describedby', 'lsub-warning');
        var title = el('h2', '', 'Turn on Live Subtitles?');
        title.id = 'lsub-title';
        var text = el('div', 'lsub-panel');
        text.id = 'lsub-warning';
        text.append(
            el('p', '', 'These subtitles can be less accurate than normal ones, and making them can slow down your stream.' + (into ? ' They\'re translated to ' + into + ' by the server, which adds more mistakes.' : '')),
            el('p', '', 'If this video has other subtitles, it\'s recommended to use those instead.'));
        var buttons = el('div', 'lsub-buttons');
        var no = el('button', 'raised emby-button', 'Cancel');
        no.type = 'button';
        var yes = el('button', 'raised emby-button', 'Turn on anyway');
        yes.type = 'button';
        buttons.append(no, yes);
        dialog.append(title, text, buttons);
        back.append(dialog);
        function shut() {
            document.removeEventListener('keydown', key, true);
            window.removeEventListener('hashchange', shut);
            back.remove();
            if (before && before.isConnected) before.focus();
        }
        // The player listens to keys too: space would pause the video instead of pressing the button.
        function key(event) {
            event.stopPropagation();
            if (event.key === 'Escape') {
                event.preventDefault();
                shut();
            } else if (event.key === 'Tab' || /^Arrow/.test(event.key)) {
                event.preventDefault();
                (document.activeElement === no ? yes : no).focus();
            }
        }
        no.addEventListener('click', shut);
        yes.addEventListener('click', function () { shut(); go(); });
        back.addEventListener('click', function (event) {
            event.stopPropagation(); // otherwise the player pauses
            if (event.target === back) shut();
        });
        document.addEventListener('keydown', key, true);
        window.addEventListener('hashchange', shut);
        document.body.append(back);
        no.focus();
    }

    function videoElement() { return document.querySelector('.videoPlayerContainer video'); }

    // Where the player is, in seconds.
    function position(now) {
        var video = videoElement();
        if (isLive(now)) return video ? video.currentTime : 0;
        return (playback.getCurrentTicks(now.player) || 0) / 1e7;
    }

    // What the subtitles belong to. Something else means starting again.
    function showing(now) {
        var sound = playback.getAudioStreamIndex(now.player);
        return isLive(now) ? now.id + '/' + playback.playSessionId(now.player) : now.id + '/' + now.source.Id + '/' + sound;
    }

    function startHeard() {
        var now = playing();
        if (heard || !now) return;
        if (now.subtitle !== null && now.subtitle >= 0) playback.setSubtitleStreamIndex(-1, now.player); // not two at the same time
        addStyle();
        var screen = el('div', 'lsub-heard');
        screen.setAttribute('aria-hidden', 'true');
        screen.append(el('div'));
        // Next to the video, below the player's buttons.
        (document.querySelector('.videoPlayerContainer') || document.body).append(screen);
        heard = { screen: screen, box: null, began: Date.now(), away: 0, of: null, id: null, lines: [], count: 0, late: 0, asking: false, lost: 0, settled: false, holding: false, asked: 0 };
        ownStyle(screen.firstChild);
        begin(now);
        heard.draw = setInterval(draw, 100);
        heard.ask = setInterval(ask, 1000);
    }

    function begin(now) {
        var mine = heard;
        if (mine.id) tell('Listen/' + mine.id + '/Stop');
        var of = showing(now);
        mine.of = of;
        mine.id = null;
        mine.lines = [];
        mine.count = 0;
        mine.late = 0;
        mine.settled = false;
        letGo(mine);
        if (!mine.box) mine.box = note();
        mine.box.say('Getting the subtitles ready…', true);
        var live = isLive(now);
        call('POST', 'Listen', {
            ItemId: live ? null : now.id,
            SourceId: now.source.Id,
            AudioIndex: live ? null : playback.getAudioStreamIndex(now.player),
            PlaySession: playback.playSessionId(now.player),
            At: Math.max(0, position(now))
        }).then(function (result) {
            if (heard !== mine || mine.of !== of) {
                tell('Listen/' + result.Id + '/Stop');
                return;
            }
            mine.id = result.Id;
            take(result, now);
        }, function (error) {
            if (heard !== mine || mine.of !== of) return;
            stopHeard(error && error.status === 403 ? 'Live Subtitles were turned off by an administrator.'
                : error && error.status === 404 ? 'Live Subtitles can\'t be made for this ' + (live ? 'channel.' : 'video.')
                    : 'The connection was lost.');
        });
    }

    // Without waiting for the answer, which has no text in it.
    function tell(path) {
        api().ajax({ type: 'POST', url: api().getUrl('LiveSubtitles/' + path) }).then(function () { }, function () { });
    }

    function letGo(mine) {
        if (!mine.holding) return;
        mine.holding = false;
        var video = videoElement();
        if (video && video.paused) video.play().catch(function () { });
    }

    function stopHeard(why) {
        var mine = heard;
        if (!mine) return;
        heard = null;
        clearInterval(mine.draw);
        clearInterval(mine.ask);
        letGo(mine);
        mine.screen.remove();
        if (mine.id) tell('Listen/' + mine.id + '/Stop');
        if (why) (mine.box || note()).say(why, false, 15);
        else if (mine.box) mine.box.shut();
    }

    function ask() {
        var mine = heard;
        if (!mine) return;
        var now = playing();
        if (!now) {
            // Also between two episodes, for a moment.
            mine.away = mine.away || Date.now();
            if (Date.now() - mine.away > 10000) stopHeard();
            return;
        }
        mine.away = 0;
        if (now.subtitle !== null && now.subtitle >= 0 && Date.now() - mine.began > 3000) {
            stopHeard(); // someone chose other subtitles
            return;
        }
        if (!mayListen(now)) {
            stopHeard();
            return;
        }
        if (mine.of !== showing(now)) {
            var video = videoElement();
            if (video && video.readyState > 1) begin(now);
            return;
        }
        if (!mine.id || (mine.asking && Date.now() - mine.asked < 15000)) return;
        mine.asking = true;
        mine.asked = Date.now();
        var id = mine.id;
        var paused = !!(videoElement() || {}).paused && !mine.holding;
        call('GET', 'Listen/' + id + '?after=' + mine.count + '&at=' + Math.max(0, position(now)).toFixed(2) + '&paused=' + paused).then(function (result) {
            mine.asking = false;
            mine.lost = 0;
            if (heard === mine && mine.id === id) take(result, now);
        }, function (error) {
            mine.asking = false;
            if (heard !== mine || mine.id !== id) return;
            if (error && error.status === 404) begin(now); // Jellyfin was restarted
            else if (++mine.lost > 10) stopHeard('The connection was lost.');
        });
    }

    function take(result, now) {
        var mine = heard;
        var live = isLive(now);
        if (result.State === 'unavailable' || result.State === 'failed') {
            stopHeard(result.Message);
            return;
        }
        if (result.State === 'ended') {
            mine.of = null; // starts again if something is still playing
            mine.id = null;
            return;
        }
        if (result.State === 'starting') {
            if (mine.box) mine.box.say(result.Message || 'Getting the subtitles ready…', true);
        } else if (result.Message) {
            if (!mine.box) mine.box = note(); // the translation model is needed after all
            mine.box.say(result.Message, true);
        } else if (mine.box && (mine.settled || !live)) {
            mine.box.shut();
            mine.box = null;
        }
        if (result.State === 'running' && live && !mine.settled) settle(mine, result);
        if (!result.Lines.length) return;
        mine.count += result.Lines.length;
        mine.lines = mine.lines.concat(result.Lines).sort(function (a, b) { return a.Start - b.Start; });
        if (live && mine.settled) {
            // Behind anyway, for example because the person went to the newest part: then they're shown as late as they come.
            var off = Math.max.apply(null, result.Lines.map(function (l) { return position(now) - l.Start; }));
            mine.late = Math.min(10, off > mine.late ? off : off > 0 ? mine.late : 0);
        }
    }

    // A channel is played right as it comes in, and words take a few seconds to recognize. So go back a bit, once.
    function settle(mine, result) {
        var video = videoElement();
        if (!video) return;
        var first = video.seekable.length ? video.seekable.start(0) : 0;
        var target = result.Edge - result.Behind;
        if (target < first) {
            // The channel was only just turned on, so there's nothing to go back to yet.
            if (video.currentTime > first + 1) video.currentTime = first + 0.05;
            if (!video.paused) {
                mine.holding = true;
                video.pause();
            }
            if (mine.box) mine.box.say('The channel starts again in ' + Math.ceil(first - target) + ' seconds, with subtitles…', true);
            return;
        }
        if (!mine.holding && video.currentTime > target + 1) video.currentTime = target;
        mine.settled = true;
        letGo(mine);
    }

    function draw() {
        var mine = heard;
        var now = mine && playing();
        if (!now) return;
        var text = '';
        if (mine.of === showing(now)) {
            var at = position(now) - mine.late;
            for (var i = mine.lines.length - 1; i >= 0; i--) {
                if (mine.lines[i].Start <= at) {
                    if (mine.lines[i].End > at) text = mine.lines[i].Text;
                    break;
                }
            }
        }
        var place = mine.screen.firstChild;
        if (place.textContent !== text) place.textContent = text;
        mine.screen.style.visibility = text ? 'visible' : 'hidden';
    }

    // The person's own choices for subtitles, as far as they're simple.
    function ownStyle(place) {
        var chosen = {};
        try {
            chosen = JSON.parse(localStorage.getItem(api().getCurrentUserId() + '-localplayersubtitleappearance3') || '{}');
        } catch (e) { /* the usual look */ }
        place.style.fontSize = { smaller: '.8em', small: '1em', large: '1.72em', larger: '2em', extralarge: '2.2em' }[chosen.textSize] || '1.36em';
        if (chosen.textWeight === 'bold') place.style.fontWeight = 'bold';
        if (chosen.textColor) place.style.color = chosen.textColor;
        if (chosen.textBackground) place.style.background = chosen.textBackground;
        var line = parseInt(chosen.verticalPosition, 10);
        if (line >= 0) {
            place.parentElement.style.bottom = 'auto';
            place.parentElement.style.top = '0';
            place.style.marginTop = 1.35 * line + 'em';
        } else if (line < 0) {
            place.style.marginBottom = 1.35 * Math.abs(line + 1) + 'em';
        }
    }

    // Jellyfin hides its subtitle button when a video has no subtitles.
    setInterval(function () {
        var button = document.querySelector('#videoOsdPage:not(.hide) .btnSubtitles');
        if (!button || !api() || !api().getCurrentUserId()) return;
        if (Date.now() - askedAt > 60000) {
            askedAt = Date.now();
            call('GET', 'Listen').then(function (result) { offered = result; }, function () { });
        }
        var now = playing();
        if (now) findMissing(now);
        if (!button.classList.contains('hide')) return;
        if (now && mayListen(now)) button.classList.remove('hide');
    }, 1000);

    document.addEventListener('click', function (event) {
        if (event.target && event.target.closest && event.target.closest('#videoOsdPage .btnSubtitles')) subtitleMenu = Date.now();
    }, true);

    var queued = false;
    function look() {
        queued = false;
        if (!subtitleMenu || !api() || !api().getCurrentUserId || !api().getCurrentUserId()) return;
        document.querySelectorAll('.actionSheet').forEach(extendSubtitleMenu);
    }

    // The menu is put straight into the page's body, so only that is watched.
    new MutationObserver(function (changes) {
        if (!queued && changes.some(function (c) { return c.addedNodes.length; })) {
            queued = true;
            requestAnimationFrame(look);
        }
    }).observe(document.body || document.documentElement, { childList: true });
})();
