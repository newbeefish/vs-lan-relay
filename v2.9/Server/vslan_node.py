#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
VSLanPlayer 联机助手 —— 云节点服务端（协议 3）
==============================================
单文件、纯标准库，UDP 数据面 + HTTP 状态面。

数据面  UDP 50500
    报文 = [1B 类型][8B 代号][4B 序号(大端)][载荷]        (struct "!B8sI")

    会话层
       1  HELLO      载荷 "昵称|机器指纹"   心跳 / 登记地址
       3  BYE                              下线
       9  NODES      -> 10 "NODES..."      节点池
      10  PING       -> 11 PONG           节点测延迟
      14  REGISTER   载荷 "昵称|指纹" -> 15 "OK" / "NEW|<新代号>"
      18  NODE_ADD   -> 19                登记新节点
      20  版本查询   -> 21 "V|版本|大小|sha"
      22  升级分片   -> 23
      30  PEER_PING  -> 31 PEER_PONG      经服务端转发给对端，测端到端延迟
      32  PAIR       载荷 目标代号        申请配对（不直接生效）
      38  PAIR_REQ   服务端→被叫          载荷 "申请方代号|昵称"
      39  PAIR_OK    被叫→服务端          载荷 申请方代号  → 双方各收 34
      44  PAIR_NO    被叫→服务端          载荷 申请方代号  → 申请方收 35
      34  PAIRED     载荷 "对端代号|对端昵称"
      35  PEER_OFF   载荷 原因：OFFLINE / REFUSED / TIMEOUT / BUSY / SELF
      36  UNPAIR
      37  PEER_GONE
      60  EMOJI                           表情，透明转发

    连接层（协议 2 的 transport，只在已配对的两端之间转发）
      70  ROOM_ASK   [reqId]
      71  ROOM_SAY   [reqId][flags] + 房间回复
      72  CONN_REQ   [handle][port_hi][port_lo]
      73  CONN_ACK   [handle]
      74  CONN_REJECT[handle]
      75  CONN_CLOSE [handle]
      76  TCP_DATA   [handle] + 字节流
      77  UDP_DATA   [handle] + 一个完整数据报

状态面  HTTP 50501
    /health    /api/stats    /api/nodes    /api/peers

用法：
    python3 vslan_node.py
    python3 vslan_node.py --name 我的节点 --official 1.2.3.4:50500
"""

import asyncio
import hashlib
import json
import os
import random
import urllib.parse
import re
import socket
import struct
import sys
import time

HDR = struct.Struct("!B8sI")
HDR_LEN = HDR.size
CODE_RE = re.compile(r"^VS\d{6}$")

PORT = int(os.environ.get("VSLAN_PORT", "50500"))
API_PORT = int(os.environ.get("VSLAN_API", "50501"))
NODE_NAME = os.environ.get("VSLAN_NAME", "联机助手官方服务器")
OFFICIAL = os.environ.get("VSLAN_OFFICIAL", "")
DATA_DIR = os.environ.get("VSLAN_DIR", "/opt/vsrelay")
UPDATE_DIR = os.path.join(DATA_DIR, "update")
STATE_FILE = os.path.join(DATA_DIR, "registry.json")
UPDATE_EXE = os.path.join(UPDATE_DIR, "vsrelay.exe")
FILE_DIR = os.path.join(DATA_DIR, "files")
NOTICE_FILE = os.path.join(DATA_DIR, "notice.json")

# 可控丢包：code -> 百分比（0~100），用于复现"丢包导致的不同步"
LOSS = {}
LOSS_STAT = {"dropped": 0}
FWD = {"in": 0, "ok": 0, "nopair": 0, "noaddr": 0}
LEGACY_DL = {"n": 0, "last": "", "at": 0}   # 旧版客户端走 UDP 分块的真实来源

# 每个客户端(按 IP)的下载限速，默认 1024 KB/s，环境变量 VSLAN_RATE_KB 可改，0 = 不限
# 每人下载限速
RATE_LIMIT = int(os.environ.get("VSLAN_RATE_KB", "4096")) * 1024
# 链路总带宽（KB/s）与给"联机本体"预留的带宽：下载只能用剩下的部分，
# 这样别人在下载时，对局数据不会被 TCP 下载挤到丢包/延迟。
LINK_KB = int(os.environ.get("VSLAN_LINK_KB", "15360"))
RESERVE_KB = int(os.environ.get("VSLAN_RESERVE_KB", "3072"))
DL_GLOBAL_KB = max(1024, LINK_KB - RESERVE_KB)
_gb = [float(DL_GLOBAL_KB * 1024), time.time()]      # 全局下载令牌桶
RELAY_METER = {"bytes": 0, "rate": 0.0, "at": time.time()}   # 联机流量实时速率

def relay_add(n):
    RELAY_METER["bytes"] += n
    now = time.time()
    dt = now - RELAY_METER["at"]
    if dt >= 1.0:
        RELAY_METER["rate"] = RELAY_METER["bytes"] / dt
        RELAY_METER["bytes"] = 0
        RELAY_METER["at"] = now
_rl = {}            # ip -> [tokens, last_ts]
_rl_last_gc = [0.0]


async def rate_limit(ip, nbytes):
    """令牌桶：每人每秒最多 RATE_LIMIT 字节，超了就 await 等一下（只堵自己这条连接）"""
    if RATE_LIMIT <= 0 or not ip:
        return
    now = time.time()
    st = _rl.get(ip)
    if st is None:
        st = [float(RATE_LIMIT), now]
        _rl[ip] = st
    if now - _rl_last_gc[0] > 600:
        _rl_last_gc[0] = now
        for k in [k for k, v in _rl.items() if now - v[1] > 120]:
            _rl.pop(k, None)
    st[0] = min(float(RATE_LIMIT), st[0] + (now - st[1]) * RATE_LIMIT)
    st[1] = now
    while st[0] < nbytes:
        await asyncio.sleep(max(0.005, (nbytes - st[0]) / RATE_LIMIT))
        now = time.time()
        st[0] = min(float(RATE_LIMIT), st[0] + (now - st[1]) * RATE_LIMIT)
        st[1] = now
    st[0] -= nbytes

    # 全局下载预算：给联机本体留出 RESERVE_KB
    now2 = time.time()
    _gb[0] = min(float(DL_GLOBAL_KB * 1024), _gb[0] + (now2 - _gb[1]) * DL_GLOBAL_KB * 1024)
    _gb[1] = now2
    while _gb[0] < nbytes:
        await asyncio.sleep(max(0.005, (nbytes - _gb[0]) / (DL_GLOBAL_KB * 1024)))
        now3 = time.time()
        _gb[0] = min(float(DL_GLOBAL_KB * 1024), _gb[0] + (now3 - _gb[1]) * DL_GLOBAL_KB * 1024)
        _gb[1] = now3
    _gb[0] -= nbytes

IDLE_TIMEOUT = 180          # 无心跳多久算掉线
PAIR_TIMEOUT = 90           # 配对后多久无数据算散伙
PEND_TIMEOUT = 40           # 等对方点「同意」的最长时间
CHUNK = 8192                # 游戏文件分片（8KB，批量下载吞吐更好）
UPD_CHUNK = 1400            # 程序更新分片（不超过 MTU，避免 IP 分片丢包）

T_HELLO, T_BYE = 1, 3
T_NODES_REQ, T_PING, T_PONG = 9, 10, 11
T_REGISTER, T_REG_ACK = 14, 15
T_NODE_ADD, T_NODE_ACK = 18, 19
T_VER_REQ, T_VER_ACK, T_UPD_REQ, T_UPD_ACK = 20, 21, 22, 23
T_PEER_PING, T_PEER_PONG = 30, 31
T_PAIR, T_PAIRED, T_PEER_OFF, T_UNPAIR, T_PEER_GONE = 32, 34, 35, 36, 37
T_PAIR_REQ, T_PAIR_OK, T_PAIR_NO = 38, 39, 44
T_EMOJI = 60
T_FILES_REQ, T_FILES_ACK, T_FILE_REQ, T_FILE_ACK = 40, 41, 42, 43
T_NODEPLAN = 80
T_TCP_ACK = 81
T_ROOM_ASK, T_ROOM_SAY = 70, 71
T_CONN_REQ, T_CONN_ACK, T_CONN_REJECT, T_CONN_CLOSE, T_TCP, T_UDP = 72, 73, 74, 75, 76, 77

FWD_TYPES = (T_ROOM_ASK, T_ROOM_SAY, T_CONN_REQ, T_CONN_ACK, T_CONN_REJECT, T_NODEPLAN, T_TCP_ACK,
             T_CONN_CLOSE, T_TCP, T_UDP, T_PEER_PING, T_PEER_PONG, T_EMOJI)


def log(*a):
    print(time.strftime("[%H:%M:%S]"), *a, flush=True)


def is_private_ip(ip):
    """内网/回环地址：节点自注册报上来的是 VPC 地址时，用数据包的真实来源地址替换"""
    if not ip:
        return True
    try:
        parts = [int(x) for x in ip.split(".")]
        if len(parts) != 4:
            return True
        a, b = parts[0], parts[1]
        if a == 10 or a == 127 or a == 0:
            return True
        if a == 192 and b == 168:
            return True
        if a == 172 and 16 <= b <= 31:
            return True
        if a == 169 and b == 254:
            return True
    except Exception:
        return True
    return False


def c8(code):
    b = code if isinstance(code, bytes) else str(code or "").encode("ascii", "ignore")
    return (b + b"        ")[:8]


def cstr(code):
    return code.decode("ascii", "ignore").strip() if isinstance(code, bytes) else str(code or "").strip()


def split_auth(payload):
    """载荷 "昵称|机器指纹" → (昵称, 指纹)"""
    s = payload.decode("utf-8", "ignore").strip()
    if "|" in s:
        nick, _, tok = s.partition("|")
        return nick.strip(), tok.strip()
    return s, ""


class State:
    def __init__(self):
        self.nicks = {}
        self.tokens = {}
        self.addrs = {}
        self.seen = {}
        self.lasts = {}
        self.pairs = {}
        self.pair_ts = {}
        self.pending = {}     # 被叫代号 -> {"from": 申请方, "ts": 时间}
        self.nodes = []
        self.dirty = False
        self.last_save = 0.0

    # --- 持久化 ---
    def load(self):
        try:
            if os.path.exists(STATE_FILE):
                d = json.load(open(STATE_FILE, "r", encoding="utf-8"))
                self.nicks = d.get("nicks") or {}
                self.tokens = d.get("tokens") or {}
                self.nodes = d.get("nodes") or []
                self.lasts = {k: int(v) for k, v in (d.get("lasts") or {}).items()}
                log("state loaded: %d codes, %d nodes" % (len(self.nicks), len(self.nodes)))
        except Exception as e:
            log("state load failed:", e)
        if not self.nodes:
            self.nodes = [{"name": NODE_NAME,
                           "host": OFFICIAL.split(":")[0] or "lantest.bvn-sports.com",
                           "port": PORT, "last": 0}]
        # 官方节点永不自动剔除：按「名字 + 端口」打标（本机即官方入口）
        for n in self.nodes:
            if (n.get("name") or "") == NODE_NAME and int(n.get("port") or PORT) == PORT:
                n["official"] = True

    def save(self, force=False):
        now = time.time()
        if not force and (not self.dirty or now - self.last_save < 5):
            return
        self.dirty = False
        self.last_save = now
        tmp = STATE_FILE + ".tmp"
        try:
            os.makedirs(DATA_DIR, exist_ok=True)
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump({"nicks": self.nicks, "tokens": self.tokens,
                           "nodes": self.nodes, "lasts": self.lasts, "saved": int(now)}, f, ensure_ascii=False)
            os.replace(tmp, STATE_FILE)
        except Exception as e:
            log("state save failed:", e)

    # --- 代号 ---
    def bind(self, code, addr, nick=None, token=None):
        self.addrs[code] = addr
        self.seen[code] = time.time()
        self.lasts[code] = int(self.seen[code])
        if nick:
            nick = nick.strip()[:24]
            if self.nicks.get(code) != nick:
                self.nicks[code] = nick
                self.dirty = True
        else:
            self.nicks.setdefault(code, "")
        if token:
            if self.tokens.get(code) != token:
                self.tokens[code] = token
                self.dirty = True
        else:
            self.tokens.setdefault(code, "")

    def owner_of(self, code):
        return self.tokens.get(code) or ""

    def nick_of(self, code):
        return self.nicks.get(code) or "玩家"

    def online(self, code):
        return code in self.addrs and (time.time() - self.seen.get(code, 0)) < IDLE_TIMEOUT

    # --- 节点池 ---
    def add_node(self, name, hostport):
        name = (name or "").strip()[:20] or "节点"
        hostport = (hostport or "").strip()
        if ":" not in hostport:
            return False
        for n in self.nodes:
            if "%s:%d" % (n.get("host"), int(n.get("port") or PORT)) == hostport:
                n["name"] = name
                n["last"] = int(time.time())
                self.dirty = True
                return True
        host, _, port = hostport.rpartition(":")
        try:
            port = int(port)
        except ValueError:
            return False
        self.nodes.append({"name": name, "host": host, "port": port,
                           "last": int(time.time()), "fail": 0, "last_ok": 0})
        self.dirty = True
        return True


def file_list():
    """游戏文件清单 "名字|sha256|大小;..."，优先用 SHA256SUMS，避免每次重算"""
    items = []
    try:
        sums = {}
        sp = os.path.join(FILE_DIR, "SHA256SUMS")
        if os.path.exists(sp):
            for ln in open(sp, encoding="utf-8", errors="ignore"):
                p = ln.split()
                if len(p) >= 2:
                    sums[p[1].lstrip("*")] = p[0]
        for fn in sorted(os.listdir(FILE_DIR)):
            fp = os.path.join(FILE_DIR, fn)
            if not os.path.isfile(fp) or fn == "SHA256SUMS":
                continue
            sha = sums.get(fn)
            if not sha:
                sha = hashlib.sha256(open(fp, "rb").read()).hexdigest()
            items.append("%s|%s|%d" % (fn, sha, os.path.getsize(fp)))
    except Exception as e:
        log("file list err:", e)
    return ";".join(items)


class Updater:
    def __init__(self):
        self.data = None
        self.ver = ""
        self.sha = ""

    def load(self):
        try:
            vf = os.path.join(UPDATE_DIR, "version.txt")
            if os.path.exists(vf):
                self.ver = open(vf, encoding="utf-8").read().strip()
            if os.path.exists(UPDATE_EXE):
                self.data = open(UPDATE_EXE, "rb").read()
                self.ver = self.ver or "0.0.0.0"
                self.sha = hashlib.sha256(self.data).hexdigest()[:16]
                log("update cached %s %d bytes" % (self.ver, len(self.data)))
        except Exception as e:
            log("update load failed:", e)


STATE = State()
UPD = Updater()
PROTO = None      # 运行时的 DatagramProtocol 实例，定时器用它主动发包
STATS = {"pairs": 0, "bytes": 0, "packets": 0, "regs": 0, "refused": 0, "since": time.time()}


CTRL_BASE = os.environ.get("VSLAN_CTRL", "https://bvnvslan.dpdns.org")
_peer_cache = {}          # code -> (peer, ts)
_peer_miss = {}           # code -> ts

def heal_pairs():
    """定期把"已注册但还没配对"的代号拿去控制面问一遍：
    不依赖控制面通知，也不用等第一个数据包。"""
    try:
        missing = [c for c in list(STATE.addrs.keys()) if not STATE.pairs.get(c)]
        for c in missing[:12]:
            peer = lookup_peer(c)
            if peer:
                STATE.pairs[c] = peer
                STATE.pairs[peer] = c
                log("自愈配对 %s <-> %s" % (c, peer))
    except Exception:
        pass

def lookup_peer(code):
    """节点自己向控制面查配对（控制面通知失败时的自愈路径）"""
    now = time.time()
    c = _peer_cache.get(code)
    if c and now - c[1] < 30:
        return c[0]
    if now - _peer_miss.get(code, 0) < 3:
        return None
    try:
        import urllib.request, json as _json
        url = "%s/api/peer?code=%s" % (CTRL_BASE, urllib.parse.quote(code))
        # 必须带 UA：Cloudflare 会 403 掉 python-urllib 的默认 UA
        req = urllib.request.Request(url, headers={"User-Agent": "VSLanNode/1.0"})
        with urllib.request.urlopen(req, timeout=2) as r:
            d = _json.loads(r.read().decode("utf-8"))
        peer = (d or {}).get("peer")
        if peer:
            _peer_cache[code] = (peer, now)
            log("向控制面查到配对 %s <-> %s" % (code, peer))
            return peer
    except Exception as e:
        pass
    _peer_miss[code] = now
    return None


class Peer(asyncio.DatagramProtocol):
    def __init__(self):
        self.tr = None

    def connection_made(self, transport):
        self.tr = transport

    def send(self, data, addr):
        try:
            if self.tr and addr:
                self.tr.sendto(data, addr)
        except Exception:
            pass

    def reply(self, typ, code, seq, payload=b"", addr=None):
        self.send(HDR.pack(typ, c8(code), seq) + payload, addr)

    def datagram_received(self, data, addr):
        if len(data) < HDR_LEN:
            return
        typ, code_b, seq = HDR.unpack(data[:HDR_LEN])
        STATS["packets"] += 1
        try:
            self.dispatch(typ, cstr(code_b), seq, data[HDR_LEN:], addr)
        except Exception as e:
            log("handler error type=%d: %r" % (typ, e))

    def dispatch(self, typ, code, seq, payload, addr):
        # ---------- 节点池 / 探测 ----------
        if typ == T_NODES_REQ:
            txt = ";".join("%s|%s:%d" % (n.get("name") or "节点", n.get("host"),
                                         int(n.get("port") or PORT)) for n in STATE.nodes)
            self.reply(T_PONG, code, seq, ("NODES" + txt).encode("utf-8"), addr)
            return

        if typ == T_PING:
            self.reply(T_PONG, code, seq, b"", addr)
            return

        if typ == T_NODE_ADD:
            txt = payload.decode("utf-8", "ignore").strip()
            name, _, hp = txt.partition("|")
            # 节点自注册报的可能是内网地址（云主机 NAT），换成数据包的真实来源 IP
            nh, _, nport = hp.rpartition(":")
            src_ip = addr[0] if addr else ""
            if nport and is_private_ip(nh) and src_ip and not is_private_ip(src_ip):
                hp = "%s:%s" % (src_ip, nport)
                log("node add: 内网地址 %s 改为来源地址 %s" % (nh, src_ip))
            ok = STATE.add_node(name or "节点", hp)
            STATE.save(True)
            self.reply(T_NODE_ACK, code, seq, b"OK" if ok else b"BAD", addr)
            log("node add [%s] %s ok=%s" % (name, hp, ok))
            return

        # ---------- 代号注册 / 查询 ----------
        if typ == T_REGISTER:
            nick, token = split_auth(payload)
            nick = nick[:24]
            reason = ""
            if not CODE_RE.match(code):
                reason = "bad-format"
            else:
                owner = STATE.owner_of(code)
                if owner and owner != token:
                    reason = "owner=" + owner[:6]
                elif not token:
                    reason = "no-token"
            if reason:
                newc = self._alloc_code()
                self.reply(T_REG_ACK, code, seq, ("NEW|" + newc).encode(), addr)
                log("register conflict %s (%s) -> %s" % (code, reason, newc))
                return
            STATE.bind(code, addr, nick, token)
            STATS["regs"] += 1
            self.reply(T_REG_ACK, code, seq, b"OK", addr)
            STATE.save()
            return


        # ---------- 游戏文件清单 / 分片 ----------
        if typ == T_FILES_REQ:
            self.reply(T_FILES_ACK, code, seq, file_list().encode("utf-8"), addr)
            return

        if typ == T_FILE_REQ and len(payload) >= 5:
            LEGACY_DL["n"] += 1
            LEGACY_DL["last"] = addr[0] if addr else ""
            if LEGACY_DL["n"] % 50 == 1:
                log("legacy udp file download from %s (第 %d 次，旧客户端，只有几十 KB/s)" % (LEGACY_DL["last"], LEGACY_DL["n"]))
            if RATE_LIMIT > 0:
                ip0 = addr[0] if addr else ""
                now0 = time.time()
                st0 = _rl.get(ip0)
                if st0 is None:
                    st0 = [float(RATE_LIMIT), now0]
                    _rl[ip0] = st0
                st0[0] = min(float(RATE_LIMIT), st0[0] + (now0 - st0[1]) * RATE_LIMIT)
                st0[1] = now0
                if st0[0] < 8192:
                    return          # 令牌不足，这轮不回，客户端会重试
                st0[0] -= 8192
            try:
                nul = payload.index(0)
                fn = payload[:nul].decode("utf-8", "ignore")
                off = struct.unpack("!I", payload[nul + 1:nul + 5])[0]
                fp = os.path.join(FILE_DIR, os.path.basename(fn))
                if os.path.isfile(fp):
                    with open(fp, "rb") as fh:
                        fh.seek(off)
                        chunk = fh.read(CHUNK)
                    self.reply(T_FILE_ACK, code, seq, struct.pack("!I", off) + chunk, addr)
            except Exception as e:
                log("file chunk err:", e)
            return

        # ---------- 版本 / 升级 ----------
        if typ == T_VER_REQ:
            d = UPD.data
            info = "V|%s|%d|%s" % (UPD.ver or "0.0.0.0", len(d) if d else 0, UPD.sha or "")
            self.reply(T_VER_ACK, code, seq, info.encode(), addr)
            return

        if typ == T_UPD_REQ and len(payload) >= 4:
            if not UPD.data:
                return
            off = struct.unpack("!I", payload[:4])[0]
            self.reply(T_UPD_ACK, code, seq,
                       struct.pack("!I", off) + UPD.data[off:off + UPD_CHUNK], addr)
            return

        # ---------- 上线 / 心跳 ----------
        if typ == T_HELLO:
            nick, token = split_auth(payload)
            STATE.bind(code, addr, nick, token)
            peer = STATE.pairs.get(code)
            if peer and STATE.online(peer):
                self.reply(T_PAIRED, code, seq,
                           ("%s|%s" % (peer, STATE.nick_of(peer))).encode("utf-8"), addr)
            STATE.save()
            return

        if typ == T_BYE:
            self._drop(code, notify=True)
            return

        # ---------- 配对（要对方点同意）----------
        if typ == T_PAIR:
            want = cstr(payload[:8])
            if not want or want == code:
                self.reply(T_PEER_OFF, code, seq, b"SELF", addr)
                return
            if not STATE.online(want):
                self.reply(T_PEER_OFF, code, seq, b"OFFLINE", addr)
                return
            if STATE.pairs.get(code) or STATE.pairs.get(want):
                self.reply(T_PEER_OFF, code, seq, b"BUSY", addr)
                return
            STATE.bind(code, addr, STATE.nicks.get(code, ""))
            now = time.time()
            old = STATE.pending.get(want)
            if old and old["from"] == code and now - old["ts"] < PEND_TIMEOUT:
                log("重复的配对申请 %s -> %s，不再打扰" % (code, want))
                return
            STATE.pending[want] = {"from": code, "ts": now}
            self.reply(T_PAIR_REQ, want, 0,
                       ("%s|%s" % (code, STATE.nick_of(code))).encode("utf-8"),
                       STATE.addrs.get(want))
            log("配对申请 %s(%s) -> %s(%s)，等对方确认"
                % (code, STATE.nick_of(code), want, STATE.nick_of(want)))
            return

        if typ == T_PAIR_OK:
            requester = cstr(payload[:8])
            p = STATE.pending.get(code)
            if not p or p["from"] != requester:
                return
            STATE.pending.pop(code, None)
            if not STATE.online(requester):
                self.reply(T_PEER_OFF, code, 0, b"OFFLINE", STATE.addrs.get(code))
                return
            self._pair(requester, code)
            return

        if typ == T_PAIR_NO:
            requester = cstr(payload[:8])
            p = STATE.pending.get(code)
            if not p or p["from"] != requester:
                return
            STATE.pending.pop(code, None)
            STATS["refused"] += 1
            self.reply(T_PEER_OFF, requester, 0, b"REFUSED", STATE.addrs.get(requester))
            log("%s 拒绝了 %s 的配对申请" % (code, requester))
            return

        if typ == T_UNPAIR:
            self._drop(code, notify=True)
            return

        # ---------- 连接层转发 ----------
        if typ in FWD_TYPES:
            if STATE.addrs.get(code) != addr:
                STATE.addrs[code] = addr
                STATE.seen[code] = time.time()
            self._forward(typ, code, seq, payload, addr)
            return

    # ------------------------------------------------------------------
    def _pair(self, a, b):
        now = time.time()
        STATE.pairs[a] = b
        STATE.pairs[b] = a
        STATE.pair_ts[a] = now
        STATE.pair_ts[b] = now
        STATS["pairs"] += 1
        self.reply(T_PAIRED, a, 0, ("%s|%s" % (b, STATE.nick_of(b))).encode("utf-8"), STATE.addrs.get(a))
        self.reply(T_PAIRED, b, 0, ("%s|%s" % (a, STATE.nick_of(a))).encode("utf-8"), STATE.addrs.get(b))
        log("已配对 %s(%s) <-> %s(%s)" % (a, STATE.nick_of(a), b, STATE.nick_of(b)))

    def _drop(self, code, notify=True):
        peer = STATE.pairs.pop(code, None)
        if peer:
            STATE.pairs.pop(peer, None)
            if notify:
                self.reply(T_PEER_GONE, peer, 0, code.encode(), STATE.addrs.get(peer))
        # 清掉和它相关的待确认申请
        for k in list(STATE.pending.keys()):
            if k == code or STATE.pending[k]["from"] == code:
                STATE.pending.pop(k, None)
        STATE.seen.pop(code, None)
        STATE.addrs.pop(code, None)

    def _alloc_code(self):
        used = STATE.nicks
        for _ in range(64):
            c = "VS%06d" % random.randint(0, 999999)
            if c not in used:
                return c
        start = random.randint(0, 999999)
        for i in range(1000000):
            c = "VS%06d" % ((start + i) % 1000000)
            if c not in used:
                return c
        return "VS%06d" % (int(time.time()) % 1000000)


    def _forward(self, typ, code, seq, payload, addr):
        FWD["in"] += 1
        peer = STATE.pairs.get(code)
        if not peer:
            peer = lookup_peer(code)
            if peer:
                STATE.pairs[code] = peer
                STATE.pairs[peer] = code
        if not peer:
            FWD["nopair"] += 1
            if FWD["nopair"] % 20 == 1:
                log("丢弃 %s 来自 %s 的包（没有配对记录）" % (code, addr[0] if addr else "?"))
            return
        dest = STATE.addrs.get(peer)
        if not dest:
            FWD["noaddr"] += 1
            if FWD["noaddr"] % 20 == 1:
                log("丢弃 %s→%s 的包（对端没在这台节点注册）" % (code, peer))
            return
        FWD["ok"] += 1
        if FWD["ok"] % 200 == 1:
            log("转发 %s→%s 类型=%d 累计 %d" % (code, peer, typ, FWD["ok"]))
        STATE.pair_ts[code] = time.time()
        # 可控丢包模拟（只影响数据面，配对/房间等控制消息不丢）
        pct = LOSS.get(code) or LOSS.get(peer) or 0
        if pct > 0 and typ in (76, 77, 81) and random.random() * 100 < pct:
            LOSS_STAT["dropped"] += 1
            return
        STATS["bytes"] += len(payload)
        relay_add(len(payload))
        self.send(HDR.pack(typ, c8(code), seq) + payload, dest)


UI_HTML = """<!DOCTYPE html>
<html lang="zh-CN"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>联机助手 · 节点面板</title>
<style>
:root{--bg:#0f1216;--card:#171b21;--line:#242a33;--txt:#e6edf3;--dim:#8b97a5;--ok:#3fb950;--warn:#d29922;--bad:#f85149;--blue:#4493f8}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--txt);font:14px/1.5 "Segoe UI","Microsoft YaHei",sans-serif}
header{padding:18px 24px;border-bottom:1px solid var(--line);display:flex;align-items:center;gap:14px;flex-wrap:wrap}
h1{font-size:18px;margin:0;font-weight:600}
.tag{font-size:12px;color:var(--dim);background:var(--card);border:1px solid var(--line);border-radius:999px;padding:2px 10px}
.dot{width:8px;height:8px;border-radius:50%;background:var(--ok);display:inline-block;margin-right:6px;box-shadow:0 0 8px var(--ok)}
main{padding:20px 24px;max-width:1180px;margin:0 auto}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(168px,1fr));gap:12px;margin-bottom:22px}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:14px 16px}
.card .k{font-size:12px;color:var(--dim);margin-bottom:6px}
.card .v{font-size:24px;font-weight:600;letter-spacing:.5px}
.card .s{font-size:11px;color:var(--dim);margin-top:4px}
section{margin-bottom:24px}
h2{font-size:14px;color:var(--dim);font-weight:600;margin:0 0 10px;text-transform:uppercase;letter-spacing:.5px}
table{width:100%;border-collapse:collapse;background:var(--card);border:1px solid var(--line);border-radius:10px;overflow:hidden}
th,td{padding:9px 12px;text-align:left;border-bottom:1px solid var(--line);font-size:13px}
th{color:var(--dim);font-weight:500;font-size:12px}
tr:last-child td{border-bottom:none}
td.mono{font-family:Consolas,monospace}
.ok{color:var(--ok)} .warn{color:var(--warn)} .bad{color:var(--bad)} .dim{color:var(--dim)}
footer{padding:16px 24px;color:var(--dim);font-size:12px;text-align:center}
</style></head><body>
<header>
  <h1>联机助手 · 节点面板</h1>
  <span class="tag" id="name">载入中…</span>
  <span class="tag"><span class="dot"></span><span id="ver">v-</span></span>
  <span class="tag" id="up">运行 -</span>
  <span class="tag" style="margin-left:auto">每 3 秒自动刷新</span>
</header>
<main>
  <div class="grid">
    <div class="card"><div class="k">在线用户</div><div class="v ok" id="online">-</div><div class="s">最近有数据包交互</div></div>
    <div class="card"><div class="k">正在配对</div><div class="v" id="paired">-</div><div class="s">当前双人会话</div></div>
    <div class="card"><div class="k">登记代号</div><div class="v" id="codes">-</div><div class="s">累计注册过的玩家</div></div>
    <div class="card"><div class="k">下载总预算</div><div class="v" id="dlg">-</div><div class="s">留 3 MB/s 给联机</div></div>
    <div class="card"><div class="k">每人限速</div><div class="v" id="peru">-</div><div class="s">同一 IP 共享</div></div>
    <div class="card"><div class="k">联机当前速率</div><div class="v ok" id="relay">-</div><div class="s">转发中的对局数据</div></div>
    <div class="card"><div class="k">今日活跃</div><div class="v" id="a24">-</div><div class="s">24 小时内出现过</div></div>
    <div class="card"><div class="k">本周活跃</div><div class="v dim" id="a7">-</div><div class="s">7 天内出现过</div></div>
    <div class="card"><div class="k">累计配对</div><div class="v dim" id="pairs_total">-</div><div class="s">历史总次数</div></div>
    <div class="card"><div class="k">收发包</div><div class="v dim" id="packets">-</div><div class="s">转发消息总数</div></div>
    <div class="card"><div class="k">转发流量</div><div class="v dim" id="bytes">-</div><div class="s">上下行合计</div></div>
    <div class="card"><div class="k">节点数</div><div class="v" id="nodes">-</div><div class="s">当前池内</div></div>
    <div class="card"><div class="k">拒绝</div><div class="v dim" id="refused">-</div><div class="s">配对失败次数</div></div>
  </div>

  <section><h2>公告（启动弹窗）</h2>
    <div class="card" style="margin-bottom:10px">
      <div class="k">标题</div><input id="nt" style="width:100%;padding:8px;background:#0b0e12;border:1px solid var(--line);border-radius:8px;color:var(--txt)" placeholder="例如：国庆联机活动">
      <div class="k" style="margin-top:10px">正文</div>
      <textarea id="nb" rows="3" style="width:100%;padding:8px;background:#0b0e12;border:1px solid var(--line);border-radius:8px;color:var(--txt)" placeholder="每次发布都会让所有用户下次启动弹一次"></textarea>
      <div style="margin-top:10px"><button onclick="pubNotice()" style="padding:8px 16px;background:var(--blue);border:none;border-radius:8px;color:#fff;cursor:pointer">发布公告</button>
      <span id="ntcur" class="dim" style="margin-left:12px"></span></div>
    </div>
  </section>

  <section><h2>丢包模拟（复现不同步用）</h2>
    <div class="card">
      <span class="k">代号</span>
      <input id="lc" placeholder="VS102098" style="width:130px;padding:6px;background:#0b0e12;border:1px solid var(--line);border-radius:8px;color:var(--txt)">
      <span class="k" style="margin-left:12px">丢包率 %</span>
      <input id="lp" value="20" style="width:70px;padding:6px;background:#0b0e12;border:1px solid var(--line);border-radius:8px;color:var(--txt)">
      <button onclick="setLoss()" style="padding:6px 14px;margin-left:10px;background:var(--warn);border:none;border-radius:8px;color:#111;cursor:pointer">设置</button>
      <button onclick="clearLoss()" style="padding:6px 14px;margin-left:6px;background:var(--line);border:none;border-radius:8px;color:var(--txt);cursor:pointer">清除</button>
      <div class="s" id="lcur" style="margin-top:8px"></div>
    </div>
  </section>

  <section><h2>节点池</h2>
    <table><thead><tr><th>名称</th><th>地址</th><th>状态</th><th>最近探活</th></tr></thead>
    <tbody id="nodebody"><tr><td colspan="4" class="dim">载入中…</td></tr></tbody></table>
  </section>

  <section><h2>在线用户</h2>
    <table><thead><tr><th>代号</th><th>昵称</th><th>状态</th><th>空闲</th></tr></thead>
    <tbody id="peerbody"><tr><td colspan="4" class="dim">载入中…</td></tr></tbody></table>
  </section>
</main>
<footer>联机助手节点状态页 · <span id="foot"></span></footer>
<script>
function fmtBytes(n){
  if(n<1024) return n+" B";
  var u=["KB","MB","GB","TB"],i=-1;
  do{n/=1024;i++}while(n>=1024&&i<u.length-1);
  return n.toFixed(n<10?2:1)+" "+u[i];
}
function fmtUp(s){
  s=Math.floor(s);var d=Math.floor(s/86400);s%=86400;
  var h=Math.floor(s/3600);s%=3600;var m=Math.floor(s/60);s%=60;
  return (d?d+"天 ":"")+(h?h+"小时 ":"")+(m?m+"分 ":"")+s+"秒";
}
function esc(s){return String(s==null?"":s).replace(/[&<>"]/g,function(c){return{"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;"}[c]})}
async function tick(){
  try{
    var st=await (await fetch("/api/stats")).json();
    document.getElementById("name").textContent=st.name||"-";
    document.getElementById("ver").textContent="v"+(st.version||"-");
    document.getElementById("up").textContent="运行 "+fmtUp(st.uptime||0);
    document.getElementById("online").textContent=st.online;
    document.getElementById("paired").textContent=st.paired;
    document.getElementById("codes").textContent=st.codes;
    document.getElementById("pairs_total").textContent=st.pairs_total;
    document.getElementById("dlg").textContent = (st.dl_global_kb==null?"-":st.dl_global_kb)+" KB/s";
    document.getElementById("peru").textContent = (st.rate_kb==null?"-":st.rate_kb)+" KB/s";
    document.getElementById("relay").textContent = (st.relay_kbps==null?"-":st.relay_kbps)+" KB/s";
    document.getElementById("a24").textContent=(st.active_24h==null?"-":st.active_24h);
    document.getElementById("a7").textContent=(st.active_7d==null?"-":st.active_7d);
    document.getElementById("packets").textContent=st.packets;
    document.getElementById("bytes").textContent=fmtBytes(st.bytes||0);
    document.getElementById("nodes").textContent=st.nodes;
    document.getElementById("refused").textContent=st.refused;
    document.getElementById("foot").textContent=st.name+" · 端口 "+(st.port||"-")+" · 下载限速 "+(st.rate_kb?st.rate_kb+" KB/s":"不限");
  }catch(e){}
  try{
    var nd=await (await fetch("/api/nodes")).json();
    var nowS=Date.now()/1000;
    var rows=(nd.nodes||[]).map(function(n){
      var stTxt="<span class=ok>在线</span>";
      if(n.official) stTxt="<span class=ok>官方</span>";
      else if(n.fail>0) stTxt="<span class=warn>异常 "+n.fail+"/3</span>";
      var ok=n.last_ok?new Date(n.last_ok*1000).toLocaleTimeString():"—";
      var age=n.last_ok?Math.round(nowS-n.last_ok):-1;
      var ageTxt=age<0?"—":(age<60?age+" 秒前":(age<3600?Math.round(age/60)+" 分前":Math.round(age/3600)+" 小时前"));
      return "<tr><td>"+esc(n.name)+"</td><td class=mono>"+esc(n.host)+":"+n.port+"</td><td>"+stTxt+"</td><td class=dim>"+ageTxt+"</td></tr>";
    }).join("");
    document.getElementById("nodebody").innerHTML=rows||'<tr><td colspan="4" class="dim">没有节点</td></tr>';
  }catch(e){}
  try{
    var pr=await (await fetch("/api/peers")).json();
    var rows=(pr.online||[]).map(function(p){
      var s=p.paired?'<span class=ok>已配对</span>':'<span class=dim>空闲</span>';
      var idle=p.idle<10?'<span class=ok>'+p.idle+'s</span>':(p.idle<60?'<span class=warn>'+p.idle+'s</span>':'<span class=bad>'+p.idle+'s</span>');
      return "<tr><td class=mono>"+esc(p.code)+"</td><td>"+esc(p.nick)+"</td><td>"+s+"</td><td>"+idle+"</td></tr>";
    }).join("");
    document.getElementById("peerbody").innerHTML=rows||'<tr><td colspan="4" class="dim">当前没有在线用户</td></tr>';
  }catch(e){}
}
async function pubNotice(){
  var t=document.getElementById("nt").value.trim();
  var b=document.getElementById("nb").value.trim();
  if(!t&&!b){ alert("标题和正文至少填一个"); return; }
  await fetch("/api/notice?set=1&title="+encodeURIComponent(t)+"&body="+encodeURIComponent(b));
  alert("已发布，用户下次启动助手会弹窗");
  loadNotice();
}
async function loadNotice(){
  try{
    var d=await (await fetch("/api/notice")).json();
    var n=d.notice||{};
    document.getElementById("nt").value=n.title||"";
    document.getElementById("nb").value=n.body||"";
    document.getElementById("ntcur").textContent=n.id?("当前公告 ID "+n.id+"（发布后再改会生成新 ID，用户会再次弹窗）"):"当前没有公告";
  }catch(e){}
}
async function setLoss(){
  var c=document.getElementById("lc").value.trim().toUpperCase();
  var p=document.getElementById("lp").value.trim();
  if(!c){ alert("填代号"); return; }
  await fetch("/api/loss?set=1&code="+encodeURIComponent(c)+"&pct="+encodeURIComponent(p));
  loadLoss();
}
async function clearLoss(){
  var c=document.getElementById("lc").value.trim().toUpperCase();
  if(!c) return;
  await fetch("/api/loss?set=1&code="+encodeURIComponent(c)+"&pct=0");
  loadLoss();
}
async function loadLoss(){
  try{
    var d=await (await fetch("/api/loss")).json();
    var ks=Object.keys(d.loss||{});
    document.getElementById("lcur").textContent = ks.length
      ? ("当前生效：" + ks.map(function(k){return k+"="+d.loss[k]+"%"}).join("  ") + "   累计丢弃 " + d.dropped + " 个包")
      : "当前没有丢包模拟";
  }catch(e){}
}
loadNotice(); loadLoss();
tick(); setInterval(tick, 3000);
</script>
</body></html>"""


class Api:
    def __init__(self, state):
        self.state = state

    async def handle(self, reader, writer):
        try:
            req = await asyncio.wait_for(reader.readline(), timeout=5)
            path = b"/"
            parts = req.split()
            if len(parts) >= 2:
                path = parts[1]
            hdrs = {}
            while True:
                ln = await reader.readline()
                if ln in (b"\r\n", b"\n", b""):
                    break
                try:
                    k, _, v = ln.decode("latin1").partition(":")
                    if k:
                        hdrs[k.strip()] = v.strip()
                except Exception:
                    pass
            raw_path = path.decode("latin1")
            pth = raw_path.split("?")[0]
            from urllib.parse import parse_qs
            try:
                qs = {k: v[0] for k, v in parse_qs(raw_path.split("?", 1)[1]).items()}
            except Exception:
                qs = {}
            if pth.startswith("/dl/"):
                from urllib.parse import unquote
                nm = unquote(pth[4:]).replace("\\", "/").split("/")[-1]
                if nm in ("update", "vsrelay.exe"):
                    fp = UPDATE_EXE
                else:
                    fp = os.path.join(FILE_DIR, nm)
                if not os.path.isfile(fp):
                    body = b'{"ok":false,"err":"not found"}'
                    writer.write(b"HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\n"
                                 b"Content-Length: " + str(len(body)).encode() + b"\r\nConnection: close\r\n\r\n" + body)
                    await writer.drain()
                    return
                size = os.path.getsize(fp)
                start = 0
                rng = ""
                try:
                    for k, v in hdrs.items():
                        if k.lower() == "range":
                            rng = v.strip()
                except Exception:
                    pass
                if rng.startswith("bytes=") and "-" in rng:
                    try:
                        start = int(rng[6:].split("-")[0] or 0)
                        if start < 0 or start >= size:
                            start = 0
                    except Exception:
                        start = 0
                if start > 0:
                    writer.write(b"HTTP/1.1 206 Partial Content\r\nContent-Type: application/octet-stream\r\n"
                                 b"Content-Range: bytes " + str(start).encode() + b"-" +
                                 str(size - 1).encode() + b"/" + str(size).encode() + b"\r\n"
                                 b"Content-Length: " + str(size - start).encode() +
                                 b"\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n")
                else:
                    writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n"
                                 b"Content-Length: " + str(size).encode() +
                                 b"\r\nAccept-Ranges: bytes\r\nConnection: close\r\n\r\n")
                cli = ""
                try:
                    cli = writer.get_extra_info("peername")[0]
                except Exception:
                    pass
                sent = 0
                with open(fp, "rb") as fh:
                    if start > 0:
                        fh.seek(start)
                        sent = start
                    while True:
                        blk = fh.read(65536)
                        if not blk:
                            break
                        await rate_limit(cli, len(blk))
                        writer.write(blk)
                        await writer.drain()
                        sent += len(blk)
                log("dl done %s from %s %d/%d bytes" % (nm, cli, sent, size))
                await writer.drain()
                return
            ctype = "text/html; charset=utf-8" if pth in ("/", "/ui", "/index.html") else "application/json; charset=utf-8"
            body = self.route(path.decode("latin1"))
            writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: " + ctype.encode() + b"\r\n"
                         b"Cache-Control: no-store\r\nContent-Length: " + str(len(body)).encode() +
                         b"\r\nConnection: close\r\n\r\n" + body)
            await writer.drain()
        except Exception:
            pass
        finally:
            try:
                await writer.close()
            except Exception:
                pass

    def route(self, path):
        global RATE_LIMIT
        st = self.state
        now = time.time()
        from urllib.parse import parse_qs
        try:
            qs = {k: v[0] for k, v in parse_qs(path.split("?", 1)[1]).items()}
        except Exception:
            qs = {}
        if path.startswith("/api/cf/pair"):
            sec = qs.get("secret", "")
            want = os.environ.get("CF_SECRET", "<NODE_SECRET>")
            if sec != want:
                return json.dumps({"ok": False, "error": "bad secret"}).encode()
            drop = (qs.get("drop") or "").strip().upper()
            if drop:
                peer = st.pairs.pop(drop, None)
                if peer:
                    st.pairs.pop(peer, None)
                log("CF 解配 %s" % drop)
                return json.dumps({"ok": True, "dropped": drop}).encode()
            a = (qs.get("a") or "").strip().upper()
            b = (qs.get("b") or "").strip().upper()
            if not a or not b:
                return json.dumps({"ok": False, "error": "a/b required"}).encode()
            st.pairs[a] = b
            st.pairs[b] = a
            st.seen[a] = now
            st.seen[b] = now
            log("CF 下发配对 %s <-> %s" % (a, b))
            return json.dumps({"ok": True, "pair": [a, b]}).encode()

        if path.startswith("/api/nodes"):
            return json.dumps({
                "ok": True,
                "self": {"name": NODE_NAME, "port": PORT},
                "nodes": [{"name": n.get("name"), "host": n.get("host"),
                           "port": int(n.get("port") or PORT), "last": n.get("last", 0),
                           "fail": int(n.get("fail") or 0), "last_ok": int(n.get("last_ok") or 0),
                           "official": bool(n.get("official"))}
                          for n in st.nodes],
            }, ensure_ascii=False).encode()

        if path.startswith("/api/peers"):
            out = []
            for c, ts in st.seen.items():
                if now - ts < IDLE_TIMEOUT:
                    out.append({"code": c, "nick": st.nick_of(c),
                                "paired": bool(st.pairs.get(c)),
                                "idle": int(now - ts)})
            out.sort(key=lambda x: x["idle"])
            return json.dumps({"ok": True, "online": out}, ensure_ascii=False).encode()

        if path.startswith("/api/codes"):
            day = now - 86400
            week = now - 86400 * 7
            out = []
            for c, n in st.nicks.items():
                last = st.lasts.get(c, 0)
                out.append({"code": c, "nick": n, "last": last})
            out.sort(key=lambda x: -x["last"])
            return json.dumps({"ok": True, "total": len(out),
                               "active_24h": sum(1 for x in out if x["last"] >= day),
                               "active_7d": sum(1 for x in out if x["last"] >= week),
                               "codes": out}, ensure_ascii=False).encode()

        if path.startswith("/api/stats"):
            return json.dumps({
                "ok": True, "name": NODE_NAME, "port": PORT,
                "online": sum(1 for t in st.seen.values() if now - t < IDLE_TIMEOUT),
                "paired": sum(1 for c in st.pairs if c in st.seen),
                "pairs_total": STATS["pairs"], "refused": STATS["refused"],
                "packets": STATS["packets"], "bytes": STATS["bytes"], "regs": STATS["regs"],
                "fwd": FWD,
                "codes": len(st.nicks), "nodes": len(st.nodes), "pending": len(st.pending),
                "active_24h": sum(1 for c in st.nicks if st.lasts.get(c, 0) >= now - 86400),
                "active_7d": sum(1 for c in st.nicks if st.lasts.get(c, 0) >= now - 86400 * 7),
                "legacy_dl": LEGACY_DL["n"],
                "link_kb": LINK_KB, "reserve_kb": RESERVE_KB, "dl_global_kb": DL_GLOBAL_KB,
                "relay_kbps": int(RELAY_METER["rate"] / 1024),
                "version": UPD.ver, "uptime": int(now - STATS["since"]), "rate_kb": RATE_LIMIT // 1024,
            }, ensure_ascii=False).encode()

        if path in ("/", "/ui", "/index.html"):
            body = ('<html><head><meta charset="utf-8"><title>联机助手节点</title></head>'
                    '<body style="font:14px sans-serif;padding:40px;color:#444">'
                    '<h2>联机助手 · 节点</h2><p>本机只提供数据转发与文件分发。</p>'
                    '<p>管理面板在控制面：<b>https://bvnvslan.dpdns.org/</b></p></body></html>')
            return body.encode("utf-8")
        if path.startswith("/api/files"):
            out = []
            sums = {}
            try:
                sp = os.path.join(FILE_DIR, "SHA256SUMS")
                if os.path.isfile(sp):
                    for ln in open(sp, encoding="utf-8"):
                        parts = ln.strip().split("  ", 1)
                        if len(parts) == 2:
                            sums[parts[1].strip()] = parts[0].strip()
            except Exception:
                pass
            try:
                for nm in sorted(os.listdir(FILE_DIR)):
                    fp = os.path.join(FILE_DIR, nm)
                    # 桥接由助手自己安装（EnsureBridge），不进游戏文件清单：
                    # 否则会被当成游戏文件去覆盖，游戏开着时还会因为文件占用而卡住
                    if os.path.isfile(fp) and nm not in ("SHA256SUMS", "LANBridge.exe"):
                        out.append({"name": nm, "size": os.path.getsize(fp), "sha": sums.get(nm, "")})
            except Exception:
                pass
            return json.dumps({"ok": True, "files": out}, ensure_ascii=False).encode()

        if path.startswith("/api/notice"):
            if qs.get("set") == "1":
                try:
                    nid = str(int(now * 1000))
                    item = {"id": nid, "title": qs.get("title", "公告")[:40],
                            "body": qs.get("body", "")[:2000], "at": int(now)}
                    with open(NOTICE_FILE, "w", encoding="utf-8") as f:
                        json.dump(item, f, ensure_ascii=False)
                    log("notice published id=%s" % nid)
                    return json.dumps({"ok": True, "notice": item}, ensure_ascii=False).encode()
                except Exception as e:
                    return json.dumps({"ok": False, "err": str(e)}).encode()
            item = {"id": "", "title": "", "body": "", "at": 0}
            try:
                if os.path.isfile(NOTICE_FILE):
                    item = json.load(open(NOTICE_FILE, encoding="utf-8"))
            except Exception:
                pass
            return json.dumps({"ok": True, "notice": item}, ensure_ascii=False).encode()

        if path.startswith("/api/rate"):
            if qs.get("set") == "1":
                try:
                    RATE_LIMIT = max(0, int(qs.get("kb") or 0)) * 1024
                    log("rate limit -> %d KB/s" % (RATE_LIMIT // 1024))
                except ValueError:
                    pass
            return json.dumps({"ok": True, "rate_kb": RATE_LIMIT // 1024}, ensure_ascii=False).encode()

        if path.startswith("/api/loss"):
            if qs.get("set") == "1":
                code = (qs.get("code") or "").strip().upper()
                try:
                    pct = max(0, min(100, int(qs.get("pct") or 0)))
                except ValueError:
                    pct = 0
                if code:
                    if pct > 0:
                        LOSS[code] = pct
                    else:
                        LOSS.pop(code, None)
                log("loss set %s = %d%%  (now %r)" % (code, pct, LOSS))
            return json.dumps({"ok": True, "loss": LOSS, "dropped": LOSS_STAT["dropped"]},
                              ensure_ascii=False).encode()

        if path == "/" or path == "/index.html":
            # 管理面板只在控制面（Cloudflare）上，节点不再提供网页；API 全部保留
            return ("<html><head><meta charset=\"utf-8\"><title>联机助手节点</title></head>"
                    "<body style=\"font:14px sans-serif;padding:40px;color:#444\">"
                    "<h2>联机助手 · 节点</h2><p>本机只提供数据转发与文件分发。</p>"
                    "<p>管理面板请访问控制面：<b>https://bvnvslan.dpdns.org/</b></p>"
                    "</body></html>").encode("utf-8")

        if path.startswith("/health"):
            return b'{"ok":true}'
        return b'{"ok":false,"err":"not found"}'


async def node_check(state):
    """每 5 分钟探一次节点池里的其他节点；连续 3 次失败（≈15 分钟）就自动剔除。
    到期/关停/挂掉的节点会自己消失，不用手工清理。官方节点永不剔除。"""
    pass  # heal_pairs disabled: it re-paired after user clicked disconnect
    await asyncio.sleep(45)
    while True:
        try:
            me = "%s:%d" % (OFFICIAL.split(":")[0], PORT)
            for n in list(state.nodes):
                host = n.get("host")
                port = int(n.get("port") or PORT)
                key = "%s:%d" % (host, port)
                if not host or key == me:
                    continue
                if n.get("official"):
                    n["last_ok"] = int(time.time())
                    continue
                ok = await probe_node(host, port, 2.5)
                if ok:
                    n["last_ok"] = int(time.time())
                    n["fail"] = 0
                else:
                    n["fail"] = int(n.get("fail") or 0) + 1
                    log("节点探活失败 %s（连续 %d 次）" % (key, n["fail"]))
                    if n["fail"] >= 3:
                        log("自动剔除失效节点 %s" % key)
                        state.nodes.remove(n)
                        state.dirty = True
            state.save()
        except Exception as e:
            log("node_check error: %r" % (e,))
        await asyncio.sleep(300)


async def probe_node(host, port, timeout):
    """发一条节点池请求，能收到回包就算活着"""
    loop = asyncio.get_running_loop()
    tr, _ = await loop.create_datagram_endpoint(lambda: asyncio.DatagramProtocol(), remote_addr=(host, port))
    fut = loop.create_future()

    class Got(asyncio.DatagramProtocol):
        def datagram_received(self, data, addr):
            if not fut.done():
                fut.set_result(True)

    got_tr, _ = await loop.create_datagram_endpoint(Got, local_addr=("0.0.0.0", 0))
    try:
        got_tr.sendto(HDR.pack(T_NODES_REQ, c8("VSPOOL01"), 1), (host, port))
        return await asyncio.wait_for(fut, timeout)
    except Exception:
        return False
    finally:
        got_tr.close()
        tr.close()


async def sweeper(state):
    while True:
        await asyncio.sleep(10)
        now = time.time()
        # 等确认超时
        for target in list(state.pending.keys()):
            p = state.pending[target]
            if now - p["ts"] > PEND_TIMEOUT:
                state.pending.pop(target, None)
                addr = state.addrs.get(p["from"])
                if addr and PROTO is not None:
                    PROTO.reply(T_PEER_OFF, p["from"], 0, b"TIMEOUT", addr)
                    log("配对申请超时：%s -> %s" % (p["from"], target))
        # 配对散伙
        for c in list(state.pairs.keys()):
            peer = state.pairs.get(c)
            if not peer:
                continue
            if now - state.pair_ts.get(c, 0) > PAIR_TIMEOUT and \
                    now - state.seen.get(c, 0) > PAIR_TIMEOUT:
                state.pairs.pop(c, None)
                if state.pairs.get(peer) == c:
                    state.pairs.pop(peer, None)
        # 掉线清理
        for c in list(state.seen.keys()):
            if now - state.seen[c] > IDLE_TIMEOUT and c not in state.pairs:
                state.seen.pop(c, None)
                state.addrs.pop(c, None)
        state.save()


def my_address(official_host, official_port):
    """算出自己的公网地址：优先 VSLAN_ADVERTISE，否则用一次 UDP connect 取本机出口 IP"""
    adv = os.environ.get("VSLAN_ADVERTISE", "").strip()
    if adv:
        return adv
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.settimeout(2)
        s.connect((official_host, official_port))
        ip = s.getsockname()[0]
        s.close()
        if ip and not ip.startswith("127."):
            return "%s:%d" % (ip, PORT)
    except Exception:
        pass
    return ""


async def announce_loop():
    """把自己登记到上游官方节点（报的是自己的地址，不是官方的地址）"""
    if not OFFICIAL:
        return
    host, _, port = OFFICIAL.partition(":")
    try:
        port = int(port or PORT)
    except ValueError:
        port = PORT
    await asyncio.sleep(3)
    while True:
        try:
            me = my_address(host, port)
            if me:
                tr, _ = await asyncio.get_running_loop().create_datagram_endpoint(
                    lambda: asyncio.DatagramProtocol(), remote_addr=(host, port))
                tr.sendto(HDR.pack(T_NODE_ADD, c8("VSNODE01"), 0) +
                          ("%s|%s" % (NODE_NAME, me)).encode("utf-8"))
                await asyncio.sleep(1)
                tr.close()
                log("announced self %s to %s:%d" % (me, host, port))
            else:
                log("announce skipped: 拿不到自己的公网地址")
        except Exception as e:
            log("announce failed: %r" % (e,))
        await asyncio.sleep(60)


async def main():
    global PROTO
    os.makedirs(DATA_DIR, exist_ok=True)
    os.makedirs(UPDATE_DIR, exist_ok=True)
    os.makedirs(FILE_DIR, exist_ok=True)
    STATE.load()
    UPD.load()

    loop = asyncio.get_running_loop()
    PROTO = Peer()
    await loop.create_datagram_endpoint(lambda: PROTO, local_addr=("0.0.0.0", PORT))
    srv = await asyncio.start_server(Api(STATE).handle, "0.0.0.0", API_PORT)
    log("VSLanPlayer node [%s] udp=%d api=%d official=%s" %
        (NODE_NAME, PORT, API_PORT, OFFICIAL or "-"))
    asyncio.create_task(sweeper(STATE))
    asyncio.create_task(node_check(STATE))
    asyncio.create_task(announce_loop())
    await srv.serve_forever()


if __name__ == "__main__":
    argv = sys.argv[1:]
    i = 0
    while i < len(argv):
        a = argv[i]
        if a in ("--name", "-n") and i + 1 < len(argv):
            NODE_NAME = argv[i + 1]
            i += 2
        elif a in ("--official", "-o") and i + 1 < len(argv):
            OFFICIAL = argv[i + 1]
            i += 2
        elif a == "--port" and i + 1 < len(argv):
            PORT = int(argv[i + 1])
            i += 2
        elif a == "--api" and i + 1 < len(argv):
            API_PORT = int(argv[i + 1])
            i += 2
        else:
            i += 1
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        STATE.save(True)
