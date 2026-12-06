#!/usr/bin/env bash
# Every configuration of exp. 0118, one after another (cwd = this experiment folder).
# Each run refuses to start while another llama-server holds the GPU.
py="${PY:-../../../.venv/Scripts/python.exe}"
run() { "$py" src/cache_bench.py --second-conversation "$@" 2>&1 | tail -n 40; }
run --name c_np2_route --np 2 --ctx 65536 --route
run --name a_today
run --name b_oneshot_nocache --oneshot-nocache
run --name c_np2_auto --np 2 --ctx 65536
run --name c_np2_unified_route --np 2 --ctx 32768 --route -- --kv-unified --no-cache-idle-slots
run --name d_np1_ckpt2_ram2g --checkpoints 2 --cache-ram 2048
run --name e_unified_overflow --np 2 --ctx 10240 --route -- --kv-unified --no-cache-idle-slots
run --name f_unified_route_ckpt2_ram2g --np 2 --ctx 32768 --route --checkpoints 2 --cache-ram 2048 -- --kv-unified --no-cache-idle-slots
