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

// 多平台聚合搜索扩展：为「网络音乐」关键词搜索提供数据。
// 契约：lx.on('request', handler)，handler 收到 { source, action, info }；
//   action = 'search' 时，info = { sourceKey, keyword, page, limit }
//   返回 { data: [ { id/songmid/hash, name, singer, albumName, interval(秒), pic, sourceKey } ] }
// 平台策略：
//   - sourceKey ∈ {wy, tx, kg, kw} → 只搜对应平台（与 LX Music 的接口对齐，逐项标记真实 sourceKey）
//   - 其它/未来 sourceKey（含脚本更新新增的平台）→ 四平台并发聚合，结果通过音源各平台分支兜底解析
// 注意：
//   1. 本文件不随主程序分发，需自行放入 %LocalAppData%\MusicPlayer\extensions\ 并启用。
//   2. 宿主 lx.request 是回调式（第三个参数为 callback，返回取消函数），不是 Promise，这里封装成 Promise 使用。
//   3. 每项结果都会作为 musicInfo 原样回传给音源脚本解析播放链，因此必须保留各平台解析所需 id：
//      wy=id，tx=songmid，kg=hash（_types 内为分音质 hash），kw=songmid（数字 rid）。

const UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36';

function jsonParse(text) {
  if (!text) return null;
  try { return JSON.parse(text); } catch (e) { return null; }
}

// HTML 实体反转义（酷狗搜索结果含 <em>/<\/em> 与实体）
function decodeText(s) {
  if (!s) return '';
  return String(s)
    .replace(/<[^>]+>/g, '')
    .replace(/&amp;/g, '&').replace(/&lt;/g, '<').replace(/&gt;/g, '>')
    .replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&nbsp;/g, ' ');
}

// 把回调式 lx.request 包成 Promise，返回已解析的 JSON（失败为 null）
function requestJson(url, headers, timeout) {
  var ms = timeout || 8000;
  return new Promise(function (resolve) {
    var settled = false;
    var timer = setTimeout(function () {
      if (settled) return;
      settled = true;
      resolve(null);
    }, ms + 1500);

    lx.request(url, { method: 'GET', headers: headers || {}, timeout: ms }, function (err, resp, body) {
      if (settled) return;
      settled = true;
      try { clearTimeout(timer); } catch (e) { }
      if (err || !resp) { resolve(null); return; }
      var b = resp.body;
      if (b && typeof b === 'object') { resolve(b); return; }
      resolve(jsonParse(typeof b === 'string' ? b : ''));
    });
  });
}

// ---------------- 网易云 wy ----------------
async function searchWy(keyword, page, limit) {
  var offset = Math.max(0, (page - 1) * limit);
  var url = 'https://music.163.com/api/cloudsearch/pc?s=' + encodeURIComponent(keyword) +
            '&type=1&offset=' + offset + '&limit=' + limit;
  var j = await requestJson(url, { 'User-Agent': UA, 'Referer': 'https://music.163.com/' });
  if (!j || !j.result || !j.result.songs) return [];

  var out = [];
  for (var i = 0; i < j.result.songs.length; i++) {
    var s = j.result.songs[i];
    var ar = s.ar || [];
    var artists = [];
    for (var k = 0; k < ar.length; k++) if (ar[k] && ar[k].name) artists.push(ar[k].name);
    var album = s.al || {};
    out.push({
      sourceKey: 'wy',
      id: s.id,
      musicId: s.id,
      name: s.name,
      singer: artists.join(' / '),
      albumName: album.name || '',
      interval: Math.floor((s.dt || 0) / 1000),
      pic: album.picUrl || ''
    });
  }
  return out;
}

// ---------------- QQ 音乐 tx ----------------
// 与 LX Music 的 tx/musicSearch + utils/crypto(zzcSign) 对齐：
// POST https://u.y.qq.com/cgi-bin/musics.fcg?sign=zzc...，sign = SHA1(body) 重排 + 异或扰码。
var TX_PART1 = [23, 14, 6, 36, 16, 40, 7, 19];
var TX_PART2 = [16, 1, 32, 12, 19, 27, 8, 5];
var TX_SCRAMBLE = [89, 39, 179, 150, 218, 82, 58, 252, 177, 52, 186, 123, 120, 64, 242, 133, 143, 161, 121, 179];
var B64_CHARS = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';

function bytesToB64(bytes) {
  var out = '';
  for (var i = 0; i < bytes.length; i += 3) {
    var b0 = bytes[i], b1 = i + 1 < bytes.length ? bytes[i + 1] : 0, b2 = i + 2 < bytes.length ? bytes[i + 2] : 0;
    var n = (b0 << 16) | (b1 << 8) | b2;
    out += B64_CHARS[(n >> 18) & 63] + B64_CHARS[(n >> 12) & 63] +
           (i + 1 < bytes.length ? B64_CHARS[(n >> 6) & 63] : '=') +
           (i + 2 < bytes.length ? B64_CHARS[n & 63] : '=');
  }
  return out;
}

function sha1Hex(text) {
  // 宿主（本播放器）提供 lx.utils.crypto.createHash('sha1')；缺省时退化为无签名
  try {
    return lx.utils.crypto.createHash('sha1').update(text).digest('hex');
  } catch (e) { return null; }
}

function zzcSign(text) {
  var hash = sha1Hex(text);
  if (!hash || hash.length < 40) return null;
  function pick(idxs) { var s = ''; for (var i = 0; i < idxs.length; i++) s += hash[idxs[i]]; return s; }
  var part3 = [];
  for (var i = 0; i < TX_SCRAMBLE.length; i++) part3.push(TX_SCRAMBLE[i] ^ parseInt(hash.slice(i * 2, i * 2 + 2), 16));
  return ('zzc' + pick(TX_PART1) + bytesToB64(part3).replace(/[\\/+=]/g, '') + pick(TX_PART2)).toLowerCase();
}

function txSearchId() {
  var guid = '';
  for (var i = 0; i < 32; i++) guid += Math.floor(Math.random() * 16).toString(16);
  var tail = String(Math.floor(Math.random() * 100000));
  while (tail.length < 5) tail = '0' + tail;
  return guid.toUpperCase() + tail;
}

// POST 版 requestJson（body 为字符串）
function requestPostJson(url, body, headers, timeout) {
  var ms = timeout || 8000;
  return new Promise(function (resolve) {
    var settled = false;
    var timer = setTimeout(function () {
      if (settled) return;
      settled = true;
      resolve(null);
    }, ms + 1500);
    lx.request(url, { method: 'POST', headers: headers || {}, body: body, timeout: ms }, function (err, resp) {
      if (settled) return;
      settled = true;
      try { clearTimeout(timer); } catch (e) { }
      if (err || !resp) { resolve(null); return; }
      var b = resp.body;
      if (b && typeof b === 'object') { resolve(b); return; }
      resolve(jsonParse(typeof b === 'string' ? b : ''));
    });
  });
}

async function searchTx(keyword, page, limit) {
  var payload = {
    comm: {
      _channelid: '0', _os_version: '6.2.9200-2', ct: '19', cv: '2151',
      guid: '1F70E520B2EAA7D25E11760783C53CA9', patch: '118',
      psrf_access_token_expiresAt: 0, psrf_qqaccess_token: '', psrf_qqopenid: '', psrf_qqunionid: '',
      tmeAppID: 'qqmusic', tmeLoginType: 0, uin: '0', wid: '7223299733393904640'
    },
    'music.search.SearchCgiService': {
      module: 'music.search.SearchCgiService',
      method: 'DoSearchForQQMusicDesktop',
      param: {
        grp: 1, num_per_page: Math.min(limit, 30), page_num: page, query: keyword,
        remoteplace: 'txt.newclient.top', search_type: 0, searchid: txSearchId()
      }
    }
  };
  var bodyText = JSON.stringify(payload);
  var sign = zzcSign(bodyText);
  if (!sign) return [];
  var j = await requestPostJson(
    'https://u.y.qq.com/cgi-bin/musics.fcg?sign=' + encodeURIComponent(sign),
    bodyText,
    { 'User-Agent': 'QQMusic 14090508(android 12)', 'Content-Type': 'application/json' });
  var req = j && (j['music.search.SearchCgiService'] || j.req);
  if (!j || j.code !== 0 || !req || req.code !== 0 || !req.data) return [];
  var data = req.data.body || {};
  var list = (data.song && data.song.list) || [];

  var out = [];
  for (var i = 0; i < list.length; i++) {
    var s = list[i];
    var file = s.file || {};
    if (!file.media_mid) continue;
    var singers = [];
    var sl = s.singer || [];
    for (var k = 0; k < sl.length; k++) if (sl[k] && sl[k].name) singers.push(sl[k].name);
    var album = s.album || {};
    var qualities = [];
    if (file.size_128mp3) qualities.push('128k');
    if (file.size_320mp3) qualities.push('320k');
    if (file.size_flac) qualities.push('flac');
    if (file.size_hires) qualities.push('flac24bit');
    var albumMid = album.mid || '';
    out.push({
      sourceKey: 'tx',
      songmid: s.mid,
      strMediaMid: file.media_mid,
      musicId: s.mid,
      name: s.title || s.name || '',
      singer: singers.join(' / '),
      albumName: album.name || '',
      interval: s.interval || 0,
      pic: albumMid ? ('https://y.gtimg.cn/music/photo_new/T002R500x500M000' + albumMid + '.jpg') : '',
      qualities: qualities
    });
  }
  return out;
}

// ---------------- 酷狗 kg ----------------
// 与 LX Music 的 kg/musicSearch 对齐：songsearch.kugou.com/song_search_v2。
async function searchKg(keyword, page, limit) {
  var url = 'https://songsearch.kugou.com/song_search_v2?platform=AndroidFilter&iscorrection=1' +
            '&keyword=' + encodeURIComponent(keyword) +
            '&hifiquality=0&pagesize=' + Math.min(limit, 30) + '&PrivilegeFilter=0&page=' + page;
  var j = await requestJson(url, { 'User-Agent': UA });
  if (!j || j.error_code !== 0 || !j.data || !j.data.lists) return [];

  function mapItem(s) {
    var types = {};
    var qualities = [];
    if (s.FileSize) { types['128k'] = { hash: s.FileHash }; qualities.push('128k'); }
    if (s.HQFileSize) { types['320k'] = { hash: s.HQFileHash }; qualities.push('320k'); }
    if (s.SQFileSize) { types['flac'] = { hash: s.SQFileHash }; qualities.push('flac'); }
    if (s.ResFileSize) { types['flac24bit'] = { hash: s.ResFileHash }; qualities.push('flac24bit'); }
    var singers = [];
    var sl = s.Singers || [];
    for (var k = 0; k < sl.length; k++) if (sl[k] && sl[k].name) singers.push(sl[k].name);
    return {
      sourceKey: 'kg',
      hash: s.FileHash,
      musicId: s.FileHash,
      name: decodeText((s.OriSongName || s.SongName || '') + (s.Suffix ? ' ' + s.Suffix : '')),
      singer: decodeText(singers.join(' / ') || s.SingerName || ''),
      albumName: decodeText(s.AlbumName || ''),
      interval: s.Duration || 0,
      pic: '',
      qualities: qualities,
      _types: types
    };
  }

  var out = [];
  var seen = {};
  var lists = j.data.lists || [];
  for (var i = 0; i < lists.length; i++) {
    var item = lists[i];
    if (!item) continue;
    var key = String(item.Audioid) + '|' + String(item.FileHash);
    if (!seen[key]) {
      seen[key] = true;
      out.push(mapItem(item));
    }
    // Grp 内为同一歌曲的其它版本
    var grp = item.Grp || [];
    for (var g = 0; g < grp.length; g++) {
      var child = grp[g];
      var ck = String(child.Audioid) + '|' + String(child.FileHash);
      if (seen[ck]) continue;
      seen[ck] = true;
      out.push(mapItem(child));
    }
  }
  return out;
}

// ---------------- 酷我 kw ----------------
// 与 LX Music 的 kw/musicSearch 对齐：search.kuwo.cn/r.s（rformat=json）。
async function searchKwOnce(keyword, page, limit) {
  var url = 'https://search.kuwo.cn/r.s?client=kt&all=' + encodeURIComponent(keyword) +
            '&pn=' + Math.max(0, page - 1) + '&rn=' + Math.min(limit, 60) +
            '&uid=794762570&ver=kwplayer_ar_9.2.2.1&vipver=1&show_copyright_off=1&newver=1' +
            '&ft=music&cluster=0&strategy=2012&encoding=utf8&rformat=json&vermerge=1&mobi=1&issubtitle=1';
  return await requestJson(url, { 'User-Agent': UA, 'Referer': 'https://www.kuwo.cn/' });
}

async function searchKw(keyword, page, limit) {
  var j = await searchKwOnce(keyword, page, limit);
  // LX：TOTAL='0' 且 SHOW='0' 时重试一次（酷我偶发空结果）
  if (j && j.TOTAL === '0' && j.SHOW === '0') j = await searchKwOnce(keyword, page, limit);
  if (!j || !j.abslist) return [];

  var out = [];
  for (var i = 0; i < j.abslist.length; i++) {
    var s = j.abslist[i];
    var rid = String(s.MUSICRID || '').replace(/^MUSIC_/i, '');
    if (!rid) continue;
    // N_MINFO: "level:...,bitrate:...,format:...,size:...;..."，bitrate 4000=flac24bit/2000=flac
    var qualities = [];
    var minfo = String(s.N_MINFO || '');
    var m, re = /bitrate:(\d+)/g;
    var seenQ = {};
    while ((m = re.exec(minfo)) !== null) {
      var br = parseInt(m[1], 10);
      var q = br >= 4000 ? 'flac24bit' : br >= 2000 ? 'flac' : br >= 320 ? '320k' : '128k';
      if (!seenQ[q]) { seenQ[q] = true; qualities.push(q); }
    }
    out.push({
      sourceKey: 'kw',
      songmid: rid,
      musicId: rid,
      name: decodeText(s.SONGNAME || ''),
      singer: decodeText(s.ARTIST || ''),
      albumName: decodeText(s.ALBUM || ''),
      interval: parseInt(s.DURATION, 10) || 0,
      pic: '',
      qualities: qualities
    });
  }
  return out;
}

// ---------------- 分发与聚合 ----------------
var PLATFORM_SEARCH = { wy: searchWy, tx: searchTx, kg: searchKg, kw: searchKw };

async function safeSearch(fn, keyword, page, limit) {
  try { return await fn(keyword, page, limit); } catch (e) { return []; }
}

lx.on('request', async function (ctx) {
  if (!ctx || ctx.action !== 'search') return null;
  var info = ctx.info || {};
  var keyword = info.keyword || '';
  var page = info.page || 1;
  var limit = info.limit || 20;
  if (!keyword) return null;

  var key = String(info.sourceKey || '').toLowerCase();

  // 已知平台：精确隔离，只搜对应平台
  if (PLATFORM_SEARCH[key]) {
    return { data: await safeSearch(PLATFORM_SEARCH[key], keyword, page, limit) };
  }

  // 未知/未来平台（脚本更新新增的 sourceKey）：四平台并发聚合，
  // 逐项标记真实 sourceKey，播放时由音源对应平台分支兜底解析。
  var parts = await Promise.all([
    safeSearch(searchWy, keyword, page, limit),
    safeSearch(searchTx, keyword, page, limit),
    safeSearch(searchKg, keyword, page, limit),
    safeSearch(searchKw, keyword, page, limit)
  ]);
  var merged = [];
  for (var i = 0; i < parts.length; i++) merged = merged.concat(parts[i]);
  return { data: merged };
});
