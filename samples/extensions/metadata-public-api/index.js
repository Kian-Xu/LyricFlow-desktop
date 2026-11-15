/*
 * SPDX-License-Identifier: Apache-2.0
 *
 * Source & license notice
 * This example ports the platform interface/protocol design from
 * LX Music Desktop (https://github.com/lyswhut/lx-music-desktop).
 * The implementation below is an independent rewrite for LyricFlow's
 * extension API; no upstream source file is copied verbatim.
 *
 * LX Music Desktop is licensed under the Apache License, Version 2.0.
 * This example is distributed under the Apache License, Version 2.0;
 * see the repository LICENSE.txt for the full license text.
 * LX Music Desktop and its authors are not affiliated with LyricFlow and
 * do not endorse this example.
 */

// 示例元数据扩展：为 wy / tx / kw / kg 提供歌词，为 wy / tx 提供封面。
// 说明：
//   1. 本文件不随主程序分发，需用户自行放入 %LocalAppData%\MusicPlayer\extensions\ 下才会生效。
//   2. 平台接口随时可能变更，请自行验证与维护；这里只演示扩展契约。
//   3. 宿主调用约定：lx.on('request', handler)，handler 收到 { source, action, info }，
//      action = 'metadata' 时返回 { lyric, cover }（两者均可为 null）。

const UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36';

// 宿主 lx.request 是回调式（第三参为 callback，返回取消函数），这里封装成 Promise 并返回原始文本
function httpGet(url, headers, timeout) {
  var ms = timeout || 8000;
  return new Promise(function (resolve) {
    var settled = false;
    var timer = setTimeout(function () {
      if (settled) return;
      settled = true;
      resolve(null);
    }, ms + 1500);

    lx.request(url, { method: 'GET', headers: headers || {}, timeout: ms }, function (err, resp) {
      if (settled) return;
      settled = true;
      try { clearTimeout(timer); } catch (e) { }
      if (err || !resp) { resolve(null); return; }
      var b = resp.body;
      if (typeof b === 'string') { resolve(b); return; }
      resolve(b == null ? null : JSON.stringify(b));
    });
  });
}

function jsonParse(text) {
  if (!text) return null;
  try { return JSON.parse(text); } catch (e) { return null; }
}

// QQ 音乐歌词接口返回 JSONP，需要剥壳并反转义 HTML 实体
function parseJsonp(text) {
  if (!text) return null;
  var start = text.indexOf('{');
  var end = text.lastIndexOf('}');
  if (start < 0 || end <= start) return null;
  var body = text.substring(start, end + 1);
  body = body.replace(/&#10;/g, '\n')
             .replace(/&quot;/g, '"')
             .replace(/&apos;/g, "'")
             .replace(/&lt;/g, '<')
             .replace(/&gt;/g, '>')
             .replace(/&amp;/g, '&');
  return jsonParse(body);
}

function pick(obj, keys) {
  if (!obj) return '';
  for (var i = 0; i < keys.length; i++) {
    var v = obj[keys[i]];
    if (v !== undefined && v !== null && String(v).trim() !== '') return String(v).trim();
  }
  return '';
}

// ---------------- 网易云 ----------------
async function wyMeta(info) {
  var id = pick(info, ['id', 'musicId']);
  if (!id) return {};
  var h = { 'User-Agent': UA, 'Referer': 'https://music.163.com/' };

  var cover = null;
  var detailText = await httpGet('https://music.163.com/api/song/detail?ids=[' + encodeURIComponent(id) + ']', h);
  var detail = jsonParse(detailText);
  if (detail && detail.songs && detail.songs.length) {
    cover = pick(detail.songs[0].album || {}, ['picUrl']);
  }

  var lyric = null;
  var lyricText = await httpGet('https://music.163.com/api/song/lyric?id=' + encodeURIComponent(id) + '&lv=-1&kv=-1&tv=-1', h);
  var lrc = jsonParse(lyricText);
  if (lrc && lrc.lrc && lrc.lrc.lyric) lyric = lrc.lrc.lyric;

  return { lyric: lyric, cover: cover };
}

// ---------------- QQ 音乐 ----------------
async function txMeta(info) {
  var songmid = pick(info, ['songmid', 'mid', 'id']);
  var albumMid = pick(info, ['albumMid', 'albummid']);
  var h = { 'User-Agent': UA, 'Referer': 'https://y.qq.com/' };

  var lyric = null;
  if (songmid) {
    var text = await httpGet('https://c.y.qq.com/lyric/fcgi-bin/fcg_query_lyric_new.fcg?songmid=' +
      encodeURIComponent(songmid) + '&format=json&nobase64=1', h);
    var obj = parseJsonp(text);
    if (obj && obj.lyric) lyric = obj.lyric;
  }

  var cover = null;
  if (albumMid) {
    cover = 'https://y.gtimg.cn/music/photo_new/T002R300x300M000' + albumMid + '.jpg';
  }

  return { lyric: lyric, cover: cover };
}

// ---------------- 酷我 ----------------
async function kwMeta(info) {
  var id = pick(info, ['musicId', 'rid', 'id']);
  if (!id) return {};
  var h = { 'User-Agent': UA, 'Referer': 'https://www.kuwo.cn/' };

  var text = await httpGet('https://m.kuwo.cn/newh5/singles/songinfoandlrc?musicId=' + encodeURIComponent(id), h);
  var obj = jsonParse(text);
  if (!obj || !obj.data || !obj.data.lrclist) return {};

  var lines = obj.data.lrclist;
  var out = [];
  for (var i = 0; i < lines.length; i++) {
    var t = Number(lines[i].time || 0);
    var mm = Math.floor(t / 60);
    var ss = (t - mm * 60).toFixed(2);
    if (ss.length < 5) ss = '0' + ss;
    out.push('[' + (mm < 10 ? '0' + mm : mm) + ':' + ss + ']' + (lines[i].line || ''));
  }
  return { lyric: out.join('\n') };
}

// ---------------- 酷狗 ----------------
async function kgMeta(info) {
  var hash = pick(info, ['hash', 'id']);
  var duration = pick(info, ['interval', 'duration']);
  if (!hash) return {};
  var h = { 'User-Agent': UA, 'Referer': 'https://www.kugou.com/' };

  var searchText = await httpGet('https://krcs.kugou.com/search?ver=1&man=yes&client=mobi&keyword=&duration=' +
    encodeURIComponent(duration) + '&hash=' + encodeURIComponent(hash), h);
  var search = jsonParse(searchText);
  if (!search || !search.candidates || !search.candidates.length) return {};

  var first = search.candidates[0];
  var dlText = await httpGet('https://lyrics.kugou.com/download?ver=1&client=pc&id=' +
    encodeURIComponent(first.id) + '&accesskey=' + encodeURIComponent(first.accesskey) +
    '&fmt=lrc&charset=utf8', h);
  var dl = jsonParse(dlText);
  if (!dl || !dl.content) return {};

  try { return { lyric: lx.utils.b64Decode(dl.content) }; }
  catch (e) { return {}; }
}

const HANDLERS = {
  wy: wyMeta,
  tx: txMeta,
  kw: kwMeta,
  kg: kgMeta
};

lx.on('request', async function (ctx) {
  if (!ctx || ctx.action !== 'metadata') return null;
  var info = ctx.info || {};
  var sourceKey = info.sourceKey || ctx.source;   // ctx.source 固定为 extension，平台键在 info.sourceKey
  var musicInfo = info.musicInfo || {};
  var fn = HANDLERS[sourceKey];
  if (!fn) return null;
  var r = await fn(musicInfo);
  return { lyric: r.lyric || null, cover: r.cover || null };
});
