import os
#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
代号（VS + 6 位数字）自测
1) 客户端 RNG 的分布与撞号率（模拟 30 万个号）
2) 服务端的占号规则矩阵（指纹/格式/重复注册）

用法：
  python test_code.py dist            # 只跑分布
  python test_code.py server [host]   # 只跑服务端规则
  python test_code.py all [host]
"""
import collections
import math
import random
import socket
import struct
import sys
import time

HDR = struct.Struct("!B8sI")
T_REGISTER, T_REG_ACK = 14, 15


# ---------------------------------------------------------------- 分布
def rng_report(n=300000):
    """按客户端的算法重算一遍：VS + 6 位，加密源 + 拒绝采样"""
    # 校验拒绝采样的数学：limit 必须是 10^6 的整数倍，这样 v % 10^6 才严格均匀
    limit = 4290000000
    assert limit % 1000000 == 0, "limit 必须是 10^6 的整数倍"
    reject = (2**32 - limit) / 2**32
    assert reject < 0.01, "丢弃比例过大，浪费随机数"
    print("  拒绝采样：接受 v < %d（丢弃 %.3f%%），limit 是 10^6 的整数倍 → 无偏" % (limit, reject * 100))

    codes = []
    for _ in range(n):
        v = random.getrandbits(32)
        while v >= limit:
            v = random.getrandbits(32)
        codes.append("VS%06d" % (v % 1000000))

    uniq = len(set(codes))
    dup = n - uniq
    # 期望撞号数：n - M*(1-(1-1/M)^n)
    M = 1000000
    expect = n - M * (1 - (1 - 1.0 / M) ** n)
    print("  生成 %d 个：唯一 %d，重复 %d（理论期望 %.1f）" % (n, uniq, dup, expect))

    # 均匀性：切成 100 个桶，卡方检验（自由度 99，5% 临界值 ≈ 123.2）
    buckets = collections.Counter()
    for c in codes:
        buckets[int(c[2:]) // 10000] += 1
    e = n / 100.0
    chi2 = sum((buckets[i] - e) ** 2 / e for i in range(100))
    print("  100 桶卡方 = %.1f（df=99，<123.2 视为均匀）%s"
          % (chi2, "PASS" if chi2 < 123.2 else "FAIL"))
    mn = min(buckets.values())
    mx = max(buckets.values())
    print("  每桶数量 最少 %d / 最多 %d / 期望 %.0f" % (mn, mx, e))
    ok = chi2 < 123.2 and abs(dup - expect) < max(10, expect * 0.2)
    return ok


# ---------------------------------------------------------------- 服务端规则
def pkt(typ, code, payload=b"", seq=0):
    return HDR.pack(typ, code.encode(), seq) + payload


class C:
    def __init__(self, host, port):
        self.ep = (host, port)
        self.s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.s.settimeout(2.0)

    def register(self, code, nick, token):
        payload = nick.encode()
        if token is not None:
            payload += b"|" + token.encode()
        self.s.sendto(pkt(T_REGISTER, code, payload), self.ep)
        d, _ = self.s.recvfrom(2048)
        typ, c8, sq = HDR.unpack(d[:13])
        assert typ == T_REG_ACK, "期望 REG_ACK，收到 %d" % typ
        return d[13:].decode("utf-8", "ignore")


def server_report(host, port):
    ok = True

    def chk(name, cond, got):
        nonlocal ok
        print(("  [PASS] " if cond else "  [FAIL] ") + name + "   " + str(got))
        if not cond:
            ok = False

    c = C(host, port)
    CODE = "VS900001"
    T1 = "TESTTOKENAAAAAAAA1"
    T2 = "TESTTOKENBBBBBBBB2"

    r = c.register(CODE, "机器甲", T1)
    chk("新机器占号 → OK", r == "OK", r)

    r = c.register(CODE, "机器人", T2)
    chk("另一台机器抢同一号 → NEW", r.startswith("NEW|"), r)
    newcode = r[4:] if r.startswith("NEW|") else ""
    chk("分配的新号格式正确", len(newcode) == 8 and newcode.startswith("VS") and newcode[2:].isdigit(), newcode)

    r = c.register(CODE, "机器甲改名", T1)
    chk("同一机器重复注册 → 仍然 OK（改昵称不影响）", r == "OK", r)

    r = c.register(CODE, "无指纹", None)
    chk("没有机器指纹 → NEW", r.startswith("NEW|"), r)

    r = c.register("VS12X456", "乱填", "TESTTOKENCCCCCCCC3")
    chk("格式不合法 → NEW", r.startswith("NEW|"), r)

    r = c.register("VSLAN001", "乱填2", "TESTTOKENCCCCCCCC3")
    chk("非 6 位数字 → NEW", r.startswith("NEW|"), r)

    FRESH = "VS900002"
    r = c.register(FRESH, "机器丁", "TESTTOKENDDDDDDDD4")
    chk("全新号 → OK", r == "OK", r)
    return ok


if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else "all"
    host = sys.argv[2] if len(sys.argv) > 2 else os.environ.get("VSLAN_HOST", "127.0.0.1")
    ok = True
    if mode in ("dist", "all"):
        print("== 代号分布 ==")
        ok = rng_report() and ok
    if mode in ("server", "all"):
        print("== 服务端占号规则 (%s) ==" % host)
        ok = server_report(host, 50500) and ok
    print()
    print("RESULT:", "ALL PASS" if ok else "FAILED")
    sys.exit(0 if ok else 1)
