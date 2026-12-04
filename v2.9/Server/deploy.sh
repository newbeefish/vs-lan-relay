#!/bin/bash
# VSLanPlayer 节点安装/升级脚本（幂等）
# 由客户端「一键导入服务器」通过 SSH 调用；也可手动：
#   sudo NODE_NAME=我的节点 OFFICIAL=lantest.bvn-sports.com:50500 bash deploy.sh
set -u

NAME="${NODE_NAME:-联机助手节点}"
OFFICIAL="${OFFICIAL-lantest.bvn-sports.com:50500}"   # 显式传空 = 官方节点，不再向上游登记
PORT="${PORT:-50500}"
API_PORT="${API_PORT:-50501}"
PY_SRC="${PY_SRC:-/tmp/vslan_node.py}"
DIR=/opt/vsrelay
SVC=vslan-node

say() { echo "[deploy] $*"; }
die() { echo "[deploy] FAILED: $*"; exit 1; }

[ "$(id -u)" = "0" ] || die "need root"
[ -f "$PY_SRC" ] || die "missing $PY_SRC"
python3 -c 'import sys' >/dev/null 2>&1 || die "python3 missing"

# 1) 停掉旧版（1.x 的 relay_node.py / vsrelay-node.service）
if systemctl list-unit-files 2>/dev/null | grep -q '^vsrelay-node\.service'; then
  say "stopping legacy vsrelay-node.service"
  systemctl stop vsrelay-node.service >/dev/null 2>&1 || true
  systemctl disable vsrelay-node.service >/dev/null 2>&1 || true
fi
pkill -f 'relay_node\.py' >/dev/null 2>&1 || true
sleep 0.3

# 2) 安装脚本
mkdir -p "$DIR" "$DIR/update" "$DIR/files"
install -m 0755 "$PY_SRC" "$DIR/vslan_node.py"
python3 -m py_compile "$DIR/vslan_node.py" || die "python syntax error"

# 3) systemd 单元
cat > "/etc/systemd/system/${SVC}.service" <<EOF
[Unit]
Description=VSLanPlayer Relay Node ($NAME)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
Environment=VSLAN_NAME=$NAME
Environment=VSLAN_OFFICIAL=$OFFICIAL
Environment=VSLAN_PORT=$PORT
Environment=VSLAN_API=$API_PORT
Environment=VSLAN_DIR=$DIR
ExecStart=/usr/bin/python3 $DIR/vslan_node.py
Restart=always
RestartSec=3
LimitNOFILE=65535
NoNewPrivileges=true

[Install]
WantedBy=multi-user.target
EOF

systemctl daemon-reload
systemctl enable "$SVC" >/dev/null 2>&1
systemctl restart "$SVC" || die "systemctl restart failed"
sleep 1.2

# 4) 放行端口（有 ufw 才动；云厂商安全组需在控制台放行 50500/udp）
if command -v ufw >/dev/null 2>&1; then
  if ufw status 2>/dev/null | grep -q 'Status: active'; then
    ufw allow "$PORT"/udp >/dev/null 2>&1 || true
    ufw allow "$API_PORT"/tcp >/dev/null 2>&1 || true
    say "ufw opened $PORT/udp $API_PORT/tcp"
  fi
fi

# 5) 自检
if ! systemctl is-active --quiet "$SVC"; then
  say "service not active, last log:"
  journalctl -u "$SVC" -n 15 --no-pager 2>/dev/null
  die "service inactive"
fi

python3 - "$PORT" <<'PY' || die "udp self-test failed"
import socket, struct, sys, time
port = int(sys.argv[1])
HDR = struct.Struct("!B8sI")
s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
s.settimeout(3)
t0 = time.time()
s.sendto(HDR.pack(10, b"VS000000", 0), ("127.0.0.1", port))
d, _ = s.recvfrom(2048)
assert len(d) >= 13 and d[0] == 11, "bad pong"
print("[deploy] udp ok %.0fms" % ((time.time() - t0) * 1000))
PY

# 6) 清理
rm -f "$DIR/relay_node.py" /tmp/vslan_node.py 2>/dev/null || true

echo "DEPLOY_OK name=$NAME port=$PORT api=$API_PORT official=$OFFICIAL"
