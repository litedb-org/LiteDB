## macOS ARM64
anchor-ckpt/v5 insert: 3.29x [2.63, 5.10] (1.91, 7.09) n=12
siblings/v5 insert: 5.76x [5.45, 7.07] (2.29, 15.18) n=12
siblings-ckpt/v5 insert: 7.74x [6.52, 11.11] (4.45, 16.33) n=12
siblings-ckpt/linger0 insert: 1.24x [1.19, 1.49] (0.51, 1.87) n=12
headroom g*v5-anchor ms insert: 1.216 ms [0.390, 1.737] (0.181, 4.940) n=12
anchor-ckpt/v5 mixed: 2.48x [2.25, 2.78] (1.48, 2.86) n=12
siblings/v5 mixed: 4.65x [3.84, 5.53] (2.52, 6.32) n=12
siblings-ckpt/v5 mixed: 5.31x [4.10, 5.80] (3.33, 7.58) n=12
siblings-ckpt/linger0 mixed: 1.38x [1.23, 1.70] (1.01, 1.92) n=12
headroom g*v5-anchor ms mixed: 1.288 ms [0.971, 1.921] (0.648, 2.720) n=12
siblings-ckpt/v5 read: 0.16x [0.15, 0.17] (0.04, 0.19) n=12
(siblings-ckpt+2probe)/v5 read: 0.43x [0.39, 0.47] (0.10, 0.55) n=12
threads4 throughput ms/request (latency/4) vs one siblings-ckpt:
  read: 0.90x [0.73, 1.40] (0.35, 2.72) n=11
  insert: 1.61x [1.26, 1.81] (1.20, 1.92) n=12
  mixed: 1.69x [1.52, 1.76] (1.23, 1.94) n=12
## Linux x64
anchor-ckpt/v5 insert: 2.97x [2.89, 3.03] (2.82, 3.21) n=12
siblings/v5 insert: 6.22x [6.08, 6.31] (5.77, 6.41) n=12
siblings-ckpt/v5 insert: 7.13x [7.07, 7.33] (6.66, 7.63) n=12
siblings-ckpt/linger0 insert: 0.99x [0.98, 1.00] (0.91, 1.04) n=12
headroom g*v5-anchor ms insert: 0.292 ms [0.273, 0.299] (0.256, 0.315) n=12
anchor-ckpt/v5 mixed: 2.20x [2.15, 2.24] (2.10, 2.26) n=12
siblings/v5 mixed: 2.36x [2.35, 2.41] (2.27, 2.43) n=12
siblings-ckpt/v5 mixed: 2.62x [2.59, 2.65] (2.55, 2.70) n=12
siblings-ckpt/linger0 mixed: 1.04x [1.03, 1.04] (1.03, 1.08) n=12
headroom g*v5-anchor ms mixed: -0.258 ms [-0.288, -0.236] (-0.327, -0.175) n=12
siblings-ckpt/v5 read: 0.27x [0.26, 0.28] (0.10, 0.29) n=12
(siblings-ckpt+2probe)/v5 read: 0.49x [0.47, 0.50] (0.17, 0.51) n=12
threads4 throughput ms/request (latency/4) vs one siblings-ckpt:
  read: 0.49x [0.47, 0.51] (0.46, 0.54) n=12
  insert: 0.83x [0.82, 0.85] (0.80, 0.90) n=12
  mixed: 0.69x [0.68, 0.70] (0.65, 0.72) n=12
## Windows x64
anchor-ckpt/v5 insert: 2.27x [2.15, 2.43] (1.31, 3.23) n=12
siblings/v5 insert: 1.84x [1.72, 1.94] (1.10, 2.33) n=12
siblings-ckpt/v5 insert: 3.57x [3.18, 3.83] (2.08, 4.09) n=12
siblings-ckpt/linger0 insert: 0.94x [0.91, 0.97] (0.79, 0.99) n=12
headroom g*v5-anchor ms insert: 8.935 ms [8.650, 9.923] (8.032, 18.728) n=12
anchor-ckpt/v5 mixed: 1.64x [1.57, 1.69] (1.49, 2.12) n=12
siblings/v5 mixed: 1.56x [1.52, 1.63] (1.41, 1.69) n=12
siblings-ckpt/v5 mixed: 2.71x [2.66, 2.76] (2.53, 3.07) n=12
siblings-ckpt/linger0 mixed: 0.95x [0.92, 0.98] (0.89, 1.07) n=12
headroom g*v5-anchor ms mixed: 9.066 ms [8.768, 10.084] (8.055, 10.784) n=12
siblings-ckpt/v5 read: 0.08x [0.08, 0.08] (0.06, 0.08) n=12
(siblings-ckpt+2probe)/v5 read: 0.33x [0.33, 0.33] (0.27, 0.33) n=12
threads4 throughput ms/request (latency/4) vs one siblings-ckpt:
  read: 0.43x [0.42, 0.43] (0.31, 0.51) n=12
  insert: 1.06x [1.00, 1.10] (0.97, 1.16) n=12
  mixed: 1.30x [1.27, 1.32] (1.17, 1.71) n=12
