import os
#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
协议 2 的对端假助手：模拟另一台机器上的助手
  --room   回答房间查询（返回假的 FIND_HOST_BACK）
  --dial   配对成功后主动发 CONN_REQ（模拟副机来连房主）
  --echo   收到 TCP/UDP 一律原样回

用法：python peer2.py <对方代号> [--room] [--dial] [--host <NODE_IP>]
"""
import base64
import socket
import struct
import sys
import time

HDR = struct.Struct("!B8sI")
import random
MY = "VS7%05d" % random.randint(0, 99999)      # 每次跑用新代号，避免上次残留的配对
TOKEN = "TESTTOKEN" + MY
NICK = "回显机器人"
HOST = os.environ.get("VSLAN_HOST", "127.0.0.1")
PORT = 50500
TARGET = sys.argv[1]
ROOM = "--room" in sys.argv
DIAL = "--dial" in sys.argv
ROOM_PAYLOAD = base64.b64encode(b"FAKE-FIND-HOST-BACK").decode()

seq = [0]
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.connect((socket.gethostbyname(HOST), PORT))
s.settimeout(0.5)


def send(typ, payload=b""):
    seq[0] = (seq[0] + 1) & 0xFFFFFFFF
    s.send(HDR.pack(typ, MY.encode(), seq[0]) + payload)


print("peer2 启动 我是=%s 目标=%s room=%s dial=%s" % (MY, TARGET, ROOM, DIAL), flush=True)
send(14, (NICK + "|" + TOKEN).encode())   # REGISTER
send(1, (NICK + "|" + TOKEN).encode())    # HELLO
time.sleep(0.4)
send(32, TARGET.encode())                          # PAIR

dialed = False
t0 = time.time()
while time.time() - t0 < 40:
    try:
        d = s.recv(70000)
    except socket.timeout:
        send(1, (NICK + "|" + TOKEN).encode())
        continue
    if len(d) < 13:
        continue
    typ = d[0]
    body = d[13:]
    if typ == 34:
        if not dialed:
            print("PAIRED: %s" % body.decode("utf-8", "ignore"), flush=True)
        if DIAL and not dialed:
            dialed = True
            time.sleep(1.0)
            send(72, bytes([1]) + bytes([17511 >> 8]) + bytes([17511 & 0xFF]))
            print("主动 CONN_REQ handle=1 port=17511", flush=True)
    elif typ == 38:
        print("PAIR_REQ: %s" % body.decode("utf-8", "ignore"), flush=True)
        send(39, TARGET.encode())
    elif typ == 70:
        req = body[0]
        if ROOM:
            send(71, bytes([req, 1]) + base64.b64decode(ROOM_PAYLOAD))
            print("ROOM_ASK %d -> 给了房间包" % req, flush=True)
        else:
            send(71, bytes([req, 0]))
    elif typ == 72:
        h = body[0]
        send(73, bytes([h]))
        print("CONN_REQ handle=%d -> ACK" % h, flush=True)
    elif typ == 73:
        print("CONN_ACK handle=%d" % body[0], flush=True)
    elif typ == 74:
        print("CONN_REJECT handle=%d" % body[0], flush=True)
    elif typ == 75:
        print("CONN_CLOSE handle=%d" % body[0], flush=True)
    elif typ == 76:
        h = body[0]
        send(76, body)
        print("TCP handle=%d %d 字节 -> 原样回" % (h, len(body) - 1), flush=True)
    elif typ == 77:
        h = body[0]
        send(77, body)
        print("UDP handle=%d %d 字节 -> 原样回" % (h, len(body) - 1), flush=True)
    elif typ == 37:
        print("PEER_GONE", flush=True)
    elif typ == 3 or typ == 0:
        pass
    elif typ == 60:
        print("EMOJI %d" % body[0], flush=True)
