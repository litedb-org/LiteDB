Candidate `14fa667b323516f9cfa7cbaf6c063d64f2f02f29`, harness `3ca482c0b5c9fbc6d27ce7a14a1438c07b06106a`. Legs: Linux x64, Windows x64, macOS ARM64

## Linux x64

| Kind | Scenario | Config | n (excl.) | median ms | p25–p75 | min–max | rep1 / rep2 median |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| one | read | v5 | 12 (0) | 0.1113 | 0.1098–0.1142 | 0.1067–0.2991 | 0.1126 / 0.1107 |
| one | read | linger0 | 12 (0) | 1.2226 | 1.2179–1.2253 | 1.1668–1.2472 | 1.2155 / 1.2261 |
| one | read | linger | 12 (0) | 0.1770 | 0.1735–0.1783 | 0.1567–0.1828 | 0.1763 / 0.1774 |
| one | read | anchor | 12 (0) | 0.0259 | 0.0254–0.0261 | 0.0239–0.0266 | 0.0260 / 0.0255 |
| one | read | anchor-ckpt | 12 (0) | 0.0260 | 0.0254–0.0262 | 0.0248–0.0267 | 0.0262 / 0.0255 |
| one | read | siblings | 12 (0) | 0.0300 | 0.0290–0.0309 | 0.0279–0.0317 | 0.0304 / 0.0298 |
| one | read | siblings-ckpt | 12 (0) | 0.0304 | 0.0289–0.0307 | 0.0278–0.0317 | 0.0304 / 0.0298 |
| four | read | v5 | 12 (0) | 0.9164 | 0.9054–0.9295 | 0.8540–0.9425 | 0.9101 / 0.9220 |
| four | read | linger0 | 12 (0) | 5.6138 | 5.4450–5.7205 | 5.0663–5.8467 | 5.6047 / 5.6341 |
| four | read | linger | 12 (0) | 0.9253 | 0.7489–1.0429 | 0.6417–1.2358 | 0.7568 / 1.0441 |
| four | read | siblings-ckpt | 12 (0) | 0.0962 | 0.0955–0.0983 | 0.0927–0.1087 | 0.0956 / 0.0985 |
| threads4 | read | threads4-siblings-ckpt | 12 (0) | 0.0580 | 0.0576–0.0615 | 0.0541–0.0647 | 0.0602 / 0.0577 |
| one | insert | v5 | 12 (0) | 0.3346 | 0.3271–0.3364 | 0.3196–0.3550 | 0.3346 / 0.3299 |
| one | insert | linger0 | 12 (0) | 2.4047 | 2.3856–2.4205 | 2.3449–2.6010 | 2.4192 / 2.3897 |
| one | insert | linger | 12 (0) | 2.3940 | 2.3863–2.4183 | 2.3593–2.6120 | 2.3940 / 2.3958 |
| one | insert | anchor | 12 (0) | 0.2106 | 0.1976–0.2160 | 0.1904–0.2576 | 0.2024 / 0.2120 |
| one | insert | anchor-ckpt | 12 (0) | 0.9788 | 0.9552–0.9967 | 0.9428–1.1396 | 0.9990 / 0.9678 |
| one | insert | siblings | 12 (0) | 2.0490 | 2.0397–2.0862 | 2.0320–2.1068 | 2.0663 / 2.0444 |
| one | insert | siblings-ckpt | 12 (0) | 2.3779 | 2.3667–2.3877 | 2.3615–2.5188 | 2.3764 / 2.3779 |
| four | insert | v5 | 12 (0) | 2.2041 | 2.1538–2.2281 | 1.9933–2.2424 | 2.2192 / 2.1667 |
| four | insert | linger0 | 12 (0) | 29.0091 | 24.6037–29.3710 | 23.9463–29.6173 | 24.8870 / 29.2420 |
| four | insert | linger | 12 (0) | 29.1607 | 24.7345–29.5813 | 24.2320–29.9535 | 26.9153 / 29.4148 |
| four | insert | siblings-ckpt | 12 (0) | 27.7232 | 27.2862–27.9278 | 23.0115–28.3455 | 27.4665 / 27.8522 |
| threads4 | insert | threads4-siblings-ckpt | 12 (0) | 7.9974 | 7.8477–8.0710 | 7.6444–8.5194 | 7.9381 / 8.0481 |
| one | mixed | v5 | 12 (0) | 1.1526 | 1.1384–1.1631 | 1.1301–1.1745 | 1.1428 / 1.1640 |
| one | mixed | linger0 | 12 (0) | 2.8878 | 2.8709–2.9084 | 2.8562–2.9306 | 2.8966 / 2.8874 |
| one | mixed | linger | 12 (0) | 2.8232 | 2.8092–2.8533 | 2.7913–2.9041 | 2.8342 / 2.8203 |
| one | mixed | anchor | 12 (0) | 1.9851 | 1.9544–1.9976 | 1.9296–2.0589 | 1.9822 / 1.9905 |
| one | mixed | anchor-ckpt | 12 (0) | 2.5345 | 2.5111–2.5451 | 2.4457–2.6348 | 2.5423 / 2.5213 |
| one | mixed | siblings | 12 (0) | 2.7361 | 2.7249–2.7465 | 2.6480–2.7621 | 2.7410 / 2.7326 |
| one | mixed | siblings-ckpt | 12 (0) | 3.0063 | 3.0002–3.0167 | 2.9724–3.0943 | 3.0078 / 3.0044 |
| four | mixed | v5 | 12 (0) | 6.5322 | 6.4595–6.6184 | 6.2100–6.9523 | 6.4920 / 6.5753 |
| four | mixed | linger0 | 12 (0) | 25.1604 | 25.0821–25.7978 | 24.4770–26.7527 | 25.5923 / 25.1454 |
| four | mixed | linger | 12 (0) | 21.5709 | 21.3455–21.7901 | 20.7705–22.7622 | 21.5032 / 21.5709 |
| four | mixed | siblings-ckpt | 12 (0) | 32.3453 | 31.8594–32.6033 | 31.5432–32.7098 | 32.4760 / 32.1523 |
| threads4 | mixed | threads4-siblings-ckpt | 12 (0) | 8.3480 | 8.2047–8.4454 | 8.0269–8.5837 | 8.4103 / 8.2662 |
| pair | read | pair-v5 | 12 (0) | 0.2144 | 0.2106–0.2185 | 0.2035–0.2298 | 0.2153 / 0.2144 |
| pair | read | pair-linger0 | 12 (0) | 1.3871 | 1.3734–1.3933 | 1.3703–1.4149 | 1.3874 / 1.3838 |
| pair | read | pair-linger | 12 (0) | 0.3188 | 0.3129–0.3211 | 0.3058–0.3263 | 0.3196 / 0.3166 |
| pair | insert | pair-v5 | 12 (0) | 0.4593 | 0.4531–0.4669 | 0.4486–0.4898 | 0.4646 / 0.4559 |
| pair | insert | pair-linger0 | 12 (0) | 2.4920 | 2.4690–2.5048 | 2.4460–2.5423 | 2.4738 / 2.5002 |
| pair | insert | pair-linger | 12 (0) | 2.5139 | 2.4928–2.5258 | 2.4816–2.5485 | 2.5120 / 2.5173 |
| writer | insert | writer-none | 12 (0) | 0.2066 | 0.2040–0.2122 | 0.1991–0.2270 | 0.2076 / 0.2059 |
| writer | insert | writer-none (medianMs) | 12 (0) | 0.1848 | 0.1838–0.1900 | 0.1772–0.2031 | 0.1874 / 0.1843 |
| writer | insert | writer-none (p99Ms) | 12 (0) | 0.2965 | 0.2822–0.3226 | 0.2632–0.4349 | 0.2817 / 0.3082 |
| writer | insert | writer-open-idle | 12 (0) | 19.5887 | 19.1777–20.1367 | 17.4836–20.4539 | 19.5887 / 19.5946 |
| writer | insert | writer-open-idle (medianMs) | 12 (0) | 17.9517 | 17.7141–18.3364 | 16.2278–20.1175 | 17.9424 / 17.9566 |
| writer | insert | writer-open-idle (p99Ms) | 12 (0) | 103.8209 | 97.0352–107.7224 | 81.5942–110.1224 | 105.3453 / 103.2783 |
| writer | insert | writer-request-linger0 | 12 (0) | 0.3561 | 0.3538–0.3698 | 0.3518–0.4919 | 0.3764 / 0.3536 |
| writer | insert | writer-request-linger0 (medianMs) | 12 (0) | 0.1815 | 0.1782–0.1875 | 0.1760–0.1941 | 0.1827 / 0.1811 |
| writer | insert | writer-request-linger0 (p99Ms) | 12 (0) | 2.7932 | 2.0412–3.9069 | 1.8201–6.7861 | 3.9113 / 1.9933 |
| writer | insert | writer-request-linger | 12 (0) | 0.3964 | 0.3746–0.4270 | 0.3575–0.4629 | 0.4282 / 0.3822 |
| writer | insert | writer-request-linger (medianMs) | 12 (0) | 0.1830 | 0.1802–0.1879 | 0.1769–0.2013 | 0.1839 / 0.1830 |
| writer | insert | writer-request-linger (p99Ms) | 12 (0) | 4.4226 | 1.9087–4.9685 | 1.7742–6.0969 | 4.9933 / 3.3310 |
| probe | probe | probe-plain | 12 (0) | 0.0120 | 0.0118–0.0121 | 0.0116–0.0124 | 0.0120 / 0.0121 |
| probe | probe | probe-plain (medianMs) | 12 (0) | 0.0111 | 0.0110–0.0111 | 0.0108–0.0115 | 0.0111 / 0.0111 |
| probe | probe | probe-plain (p99Ms) | 12 (0) | 0.0321 | 0.0316–0.0326 | 0.0306–0.0349 | 0.0322 / 0.0319 |
| probe | probe | probe-encrypted | 12 (0) | 0.0119 | 0.0118–0.0121 | 0.0117–0.0123 | 0.0118 / 0.0120 |
| probe | probe | probe-encrypted (medianMs) | 12 (0) | 0.0110 | 0.0110–0.0111 | 0.0109–0.0113 | 0.0111 / 0.0110 |
| probe | probe | probe-encrypted (p99Ms) | 12 (0) | 0.0314 | 0.0309–0.0322 | 0.0301–0.0326 | 0.0307 / 0.0318 |

| Comparison (paired by round) | median [p25, p75] (min, max) |
| --- | --- |
| A linger/v5 read | 1.58x [1.55, 1.59] (0.52, 1.63) n=12 |
| A linger0/v5 read | 11.00x [10.70, 11.12] (3.90, 11.48) n=12 |
| anchor/v5 read | 0.23x [0.23, 0.23] (0.08, 0.24) n=12 |
| A linger/v5 insert | 7.28x [7.13, 7.35] (7.10, 7.42) n=12 |
| A linger0/v5 insert | 7.27x [7.13, 7.33] (7.02, 7.46) n=12 |
| anchor/v5 insert | 0.63x [0.59, 0.67] (0.57, 0.75) n=12 |
| A linger/v5 mixed | 2.47x [2.42, 2.49] (2.38, 2.52) n=12 |
| A linger0/v5 mixed | 2.50x [2.48, 2.53] (2.46, 2.57) n=12 |
| anchor/v5 mixed | 1.73x [1.70, 1.75] (1.65, 1.78) n=12 |
| B linger/linger0 insert | 1.00x [1.00, 1.01] (0.99, 1.01) n=12 |
| B linger/linger0 mixed | 0.98x [0.97, 0.99] (0.96, 1.00) n=12 |
| B linger/linger0 read | 0.14x [0.14, 0.15] (0.13, 0.15) n=12 |
| C (anchor+2*probe-plain)/v5 read | 0.45x [0.44, 0.45] (0.16, 0.46) n=12 |
| C (anchor+2*probe-encrypted)/v5 read | 0.45x [0.44, 0.45] (0.16, 0.47) n=12 |
| D (siblings-ckpt+2*probe)/v5 insert | 7.20x [7.14, 7.40] (6.73, 7.70) n=12 |
| E anchor-ckpt-anchor ms insert | 0.754 ms [0.743, 0.805] (0.730, 0.882) n=12 |
| E gap ms insert | 1.907 ms [1.893, 1.914] (1.856, 2.048) n=12 |
| F siblings-ckpt-anchor-ckpt ms insert | 1.412 ms [1.373, 1.426] (1.226, 1.515) n=12 |
| G siblings/siblings-ckpt insert | 0.86x [0.86, 0.87] (0.84, 0.89) n=12 |
| D (siblings-ckpt+2*probe)/v5 mixed | 2.64x [2.61, 2.67] (2.57, 2.72) n=12 |
| E anchor-ckpt-anchor ms mixed | 0.525 ms [0.505, 0.577] (0.451, 0.705) n=12 |
| E gap ms mixed | 1.302 ms [1.287, 1.338] (1.254, 1.398) n=12 |
| F siblings-ckpt-anchor-ckpt ms mixed | 0.477 ms [0.460, 0.513] (0.370, 0.634) n=12 |
| G siblings/siblings-ckpt mixed | 0.91x [0.90, 0.91] (0.86, 0.92) n=12 |
| H open-idle/none medianMs | 96.69x [93.00, 100.18] (80.89, 108.98) n=12 |
| H request-linger/request-linger0 medianMs | 1.01x [0.99, 1.03] (0.94, 1.09) n=12 |
| H request-linger0/none medianMs | 0.98x [0.95, 1.01] (0.87, 1.05) n=12 |
| H open-idle/none latencyMs | 94.58x [89.74, 98.70] (78.57, 99.81) n=12 |
| H request-linger/request-linger0 latencyMs | 1.08x [1.01, 1.11] (0.94, 1.26) n=12 |
| H request-linger0/none latencyMs | 1.74x [1.72, 1.80] (1.57, 2.38) n=12 |
| H open-idle/none p99Ms | 337.75x [307.55, 369.03] (227.67, 411.76) n=12 |
| H request-linger/request-linger0 p99Ms | 1.07x [0.99, 1.62] (0.42, 2.35) n=12 |
| H request-linger0/none p99Ms | 8.01x [6.31, 13.30] (5.56, 25.78) n=12 |
| I 2*probe-plain/v5 read | 0.2149x [0.2103, 0.2190] (0.0773, 0.2291) n=12 |
| I 2*probe-encrypted/v5 read | 0.2136x [0.2089, 0.2169] (0.0784, 0.2309) n=12 |
| J pair linger/linger0 read | 0.23x [0.23, 0.23] (0.22, 0.23) n=12 |
| J pair linger/v5 read | 1.47x [1.46, 1.50] (1.41, 1.53) n=12 |
| J pair linger0/v5 read | 6.44x [6.33, 6.60] (6.02, 6.79) n=12 |
| J pair linger/linger0 insert | 1.01x [1.01, 1.01] (0.99, 1.03) n=12 |
| J pair linger/v5 insert | 5.45x [5.41, 5.53] (5.13, 5.57) n=12 |
| J pair linger0/v5 insert | 5.43x [5.31, 5.50] (5.12, 5.51) n=12 |
| K four linger0/v5 read | 6.10x [5.93, 6.20] (5.38, 6.85) n=12 |
| K four linger/v5 read | 1.04x [0.83, 1.12] (0.70, 1.37) n=12 |
| K four siblings-ckpt/v5 read | 0.11x [0.10, 0.11] (0.10, 0.12) n=12 |
| L threads4/siblings-ckpt one read | 1.97x [1.88, 2.02] (1.84, 2.17) n=12 |
| L threads4/v5 four read | 0.06x [0.06, 0.07] (0.06, 0.07) n=12 |
| K four linger0/v5 insert | 13.25x [11.19, 13.48] (10.80, 13.70) n=12 |
| K four linger/v5 insert | 13.29x [11.94, 13.37] (11.07, 14.02) n=12 |
| K four siblings-ckpt/v5 insert | 12.59x [12.51, 12.83] (10.26, 13.70) n=12 |
| L threads4/siblings-ckpt one insert | 3.34x [3.26, 3.39] (3.18, 3.59) n=12 |
| L threads4/v5 four insert | 3.62x [3.56, 3.74] (3.50, 4.04) n=12 |
| K four linger0/v5 mixed | 3.86x [3.83, 3.89] (3.79, 4.30) n=12 |
| K four linger/v5 mixed | 3.29x [3.22, 3.36] (3.12, 3.57) n=12 |
| K four siblings-ckpt/v5 mixed | 4.91x [4.81, 5.01] (4.70, 5.25) n=12 |
| L threads4/siblings-ckpt one mixed | 2.78x [2.74, 2.80] (2.61, 2.87) n=12 |
| L threads4/v5 four mixed | 1.27x [1.23, 1.30] (1.19, 1.35) n=12 |

| Cell | processes | idle after loop | pair idle after request | peer requests | peer idle after request |
| --- | ---: | ---: | ---: | ---: | ---: |
| four read linger | 48 | 48 | 0 | 0 | 0 |
| one read linger | 12 | 12 | 0 | 0 | 0 |
| pair read pair-linger | 24 | 24 | 2400 | 0 | 0 |
| writer insert writer-open-idle | 24 | 0 | 0 | 12 | 0 |
| writer insert writer-request-linger | 24 | 0 | 0 | 221 | 100 |
| writer insert writer-request-linger0 | 24 | 0 | 0 | 210 | 0 |

Excluded samples: 0

## Windows x64

| Kind | Scenario | Config | n (excl.) | median ms | p25–p75 | min–max | rep1 / rep2 median |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| one | read | v5 | 12 (0) | 0.4135 | 0.4112–0.4166 | 0.4072–0.4965 | 0.4153 / 0.4123 |
| one | read | linger0 | 12 (0) | 3.8156 | 3.7790–3.8401 | 3.7510–3.8540 | 3.7878 / 3.8311 |
| one | read | linger | 12 (0) | 0.9977 | 0.9928–1.0120 | 0.9888–1.0262 | 1.0059 / 0.9925 |
| one | read | anchor | 12 (0) | 0.0273 | 0.0271–0.0280 | 0.0258–0.0287 | 0.0280 / 0.0273 |
| one | read | anchor-ckpt | 12 (0) | 0.0278 | 0.0273–0.0278 | 0.0265–0.0289 | 0.0276 / 0.0278 |
| one | read | siblings | 12 (0) | 0.0316 | 0.0314–0.0326 | 0.0302–0.0367 | 0.0316 / 0.0317 |
| one | read | siblings-ckpt | 12 (0) | 0.0314 | 0.0312–0.0315 | 0.0309–0.0319 | 0.0315 / 0.0312 |
| four | read | v5 | 12 (0) | 1.9554 | 1.9256–1.9691 | 1.8845–2.0770 | 1.9372 / 1.9687 |
| four | read | linger0 | 12 (0) | 112.0577 | 110.8833–112.9886 | 109.6928–114.9967 | 112.4707 / 111.2244 |
| four | read | linger | 12 (0) | 4.5958 | 4.2002–5.1523 | 3.6423–5.8692 | 4.9299 / 4.3022 |
| four | read | siblings-ckpt | 12 (0) | 0.2236 | 0.1973–0.3482 | 0.1171–0.5625 | 0.2770 / 0.2236 |
| threads4 | read | threads4-siblings-ckpt | 12 (0) | 0.0539 | 0.0529–0.0544 | 0.0399–0.0635 | 0.0542 / 0.0530 |
| one | insert | v5 | 12 (0) | 8.0737 | 7.9221–8.8362 | 7.5855–14.5830 | 7.9816 / 8.4495 |
| one | insert | linger0 | 12 (0) | 31.1993 | 30.3638–32.3915 | 29.2084–37.7898 | 31.7667 / 31.0363 |
| one | insert | linger | 12 (0) | 30.9312 | 30.2209–31.7264 | 28.4131–33.2979 | 30.3561 / 31.7599 |
| one | insert | anchor | 12 (0) | 3.2941 | 3.1344–3.3213 | 2.9756–3.3653 | 3.1925 / 3.3112 |
| one | insert | anchor-ckpt | 12 (0) | 19.0449 | 17.6984–20.4015 | 16.6156–25.6841 | 17.6086 / 19.1720 |
| one | insert | siblings | 12 (0) | 15.1939 | 14.9196–15.9390 | 13.9343–18.4568 | 15.1939 / 15.1165 |
| one | insert | siblings-ckpt | 12 (0) | 29.5319 | 27.8950–30.4781 | 26.6877–32.0409 | 29.5404 / 29.2941 |
| four | insert | v5 | 12 (0) | 27.7685 | 27.3200–29.1846 | 26.6933–40.3748 | 28.5576 / 27.7103 |
| four | insert | linger0 | 12 (0) | 187.7701 | 180.0110–201.1246 | 174.9502–1055.2921 | 195.8773 / 181.6064 |
| four | insert | linger | 12 (0) | 192.4484 | 183.1265–201.7888 | 175.9610–234.1796 | 188.6823 / 197.3812 |
| four | insert | siblings-ckpt | 12 (0) | 139.8359 | 135.3265–147.6385 | 133.1893–192.5501 | 137.0124 / 142.1840 |
| threads4 | insert | threads4-siblings-ckpt | 12 (0) | 123.1782 | 121.9234–124.5815 | 117.8715–129.6285 | 123.1415 / 123.4357 |
| one | mixed | v5 | 12 (0) | 9.2650 | 8.9753–9.9317 | 8.9021–10.2667 | 9.1744 / 9.4224 |
| one | mixed | linger0 | 12 (0) | 26.8197 | 26.4796–27.2117 | 25.5168–28.7241 | 26.8197 / 26.8617 |
| one | mixed | linger | 12 (0) | 26.6786 | 26.1522–27.8998 | 25.0645–28.8629 | 26.2878 / 27.3109 |
| one | mixed | anchor | 12 (0) | 4.6739 | 4.5288–5.0319 | 4.3159–5.5602 | 4.5956 / 4.7552 |
| one | mixed | anchor-ckpt | 12 (0) | 15.4470 | 15.1949–15.8763 | 14.4432–18.8778 | 15.4282 / 15.5701 |
| one | mixed | siblings | 12 (0) | 14.7605 | 14.5486–15.0643 | 14.1317–15.5054 | 14.7916 / 14.6065 |
| one | mixed | siblings-ckpt | 12 (0) | 25.3325 | 25.0604–26.0509 | 24.1496–27.6355 | 25.2217 / 26.0512 |
| four | mixed | v5 | 12 (0) | 38.2509 | 37.8555–39.7107 | 36.9939–49.9078 | 38.2509 / 38.6994 |
| four | mixed | linger0 | 12 (0) | 244.7879 | 238.5241–247.1856 | 236.3745–260.8043 | 240.9994 / 245.7032 |
| four | mixed | linger | 12 (0) | 197.2934 | 193.7211–201.7485 | 181.9926–207.1111 | 196.8558 / 197.2934 |
| four | mixed | siblings-ckpt | 12 (0) | 200.3851 | 198.0046–202.2798 | 191.3105–226.5852 | 197.9336 / 200.9211 |
| threads4 | mixed | threads4-siblings-ckpt | 12 (0) | 130.5537 | 128.7358–134.4707 | 126.4145–170.6561 | 129.3059 / 136.6879 |
| pair | read | pair-v5 | 12 (0) | 0.6031 | 0.5913–0.6111 | 0.5658–0.6453 | 0.5967 / 0.6092 |
| pair | read | pair-linger0 | 12 (0) | 4.1902 | 4.1758–4.2329 | 4.1251–4.4593 | 4.1891 / 4.2046 |
| pair | read | pair-linger | 12 (0) | 1.2605 | 1.2456–1.2688 | 1.2382–1.2944 | 1.2617 / 1.2592 |
| pair | insert | pair-v5 | 12 (0) | 8.2595 | 7.9168–8.4557 | 6.9306–9.1054 | 8.0379 / 8.4133 |
| pair | insert | pair-linger0 | 12 (0) | 30.7404 | 29.6461–32.0897 | 28.6595–34.3942 | 29.5695 / 31.4443 |
| pair | insert | pair-linger | 12 (0) | 30.1064 | 29.5308–30.4558 | 28.8333–34.2568 | 29.6959 / 30.2942 |
| writer | insert | writer-none | 12 (0) | 3.3102 | 3.2428–3.5165 | 3.0976–3.8789 | 3.2417 / 3.5627 |
| writer | insert | writer-none (medianMs) | 12 (0) | 2.8517 | 2.7659–3.0655 | 2.7367–3.2302 | 2.7654 / 3.0892 |
| writer | insert | writer-none (p99Ms) | 12 (0) | 15.0367 | 11.6403–16.1041 | 7.5688–22.5170 | 14.5066 / 15.7564 |
| writer | insert | writer-open-idle | 12 (0) | 32.6772 | 32.2586–33.0432 | 31.7225–37.4804 | 32.5787 / 32.7222 |
| writer | insert | writer-open-idle (medianMs) | 12 (0) | 27.3147 | 27.1348–27.4303 | 26.7065–28.6788 | 27.2467 / 27.4580 |
| writer | insert | writer-open-idle (p99Ms) | 12 (0) | 226.2064 | 225.2282–231.5852 | 219.9604–240.5171 | 225.8526 / 228.5281 |
| writer | insert | writer-request-linger0 | 12 (0) | 16.2427 | 15.6664–17.1849 | 15.0772–19.6013 | 15.7788 / 16.5718 |
| writer | insert | writer-request-linger0 (medianMs) | 12 (0) | 5.1903 | 5.1260–5.3598 | 5.0022–5.7264 | 5.1380 / 5.2789 |
| writer | insert | writer-request-linger0 (p99Ms) | 12 (0) | 123.3776 | 122.7005–125.5950 | 120.2740–153.3862 | 123.3776 / 124.1612 |
| writer | insert | writer-request-linger | 12 (0) | 19.1008 | 18.2882–19.6127 | 17.3094–20.2120 | 18.2211 / 19.4495 |
| writer | insert | writer-request-linger (medianMs) | 12 (0) | 6.1833 | 6.0640–6.4141 | 5.8717–6.5332 | 6.1357 / 6.4310 |
| writer | insert | writer-request-linger (p99Ms) | 12 (0) | 132.8490 | 126.0304–136.9398 | 123.3525–139.4521 | 128.2749 / 136.1132 |
| probe | probe | probe-plain | 12 (0) | 0.0523 | 0.0518–0.0524 | 0.0516–0.0540 | 0.0523 / 0.0521 |
| probe | probe | probe-plain (medianMs) | 12 (0) | 0.0488 | 0.0485–0.0490 | 0.0480–0.0493 | 0.0488 / 0.0486 |
| probe | probe | probe-plain (p99Ms) | 12 (0) | 0.0900 | 0.0881–0.0909 | 0.0813–0.0962 | 0.0898 / 0.0900 |
| probe | probe | probe-encrypted | 12 (0) | 0.0523 | 0.0520–0.0527 | 0.0519–0.0561 | 0.0523 / 0.0524 |
| probe | probe | probe-encrypted (medianMs) | 12 (0) | 0.0488 | 0.0486–0.0491 | 0.0485–0.0497 | 0.0488 / 0.0488 |
| probe | probe | probe-encrypted (p99Ms) | 12 (0) | 0.0912 | 0.0903–0.0940 | 0.0896–0.0968 | 0.0910 / 0.0919 |

| Comparison (paired by round) | median [p25, p75] (min, max) |
| --- | --- |
| A linger/v5 read | 2.43x [2.39, 2.47] (2.00, 2.48) n=12 |
| A linger0/v5 read | 9.19x [9.14, 9.29] (7.75, 9.44) n=12 |
| anchor/v5 read | 0.07x [0.07, 0.07] (0.05, 0.07) n=12 |
| A linger/v5 insert | 3.76x [3.48, 3.92] (2.28, 4.11) n=12 |
| A linger0/v5 insert | 3.88x [3.52, 4.05] (2.15, 4.60) n=12 |
| anchor/v5 insert | 0.39x [0.38, 0.41] (0.22, 0.44) n=12 |
| A linger/v5 mixed | 2.87x [2.76, 2.94] (2.62, 3.15) n=12 |
| A linger0/v5 mixed | 2.87x [2.73, 2.94] (2.63, 3.06) n=12 |
| anchor/v5 mixed | 0.51x [0.48, 0.52] (0.44, 0.61) n=12 |
| B linger/linger0 insert | 0.98x [0.97, 1.01] (0.80, 1.06) n=12 |
| B linger/linger0 mixed | 1.02x [0.98, 1.05] (0.93, 1.06) n=12 |
| B linger/linger0 read | 0.26x [0.26, 0.27] (0.26, 0.27) n=12 |
| C (anchor+2*probe-plain)/v5 read | 0.32x [0.32, 0.32] (0.26, 0.33) n=12 |
| C (anchor+2*probe-encrypted)/v5 read | 0.32x [0.32, 0.32] (0.28, 0.34) n=12 |
| D (siblings-ckpt+2*probe)/v5 insert | 3.58x [3.19, 3.84] (2.09, 4.11) n=12 |
| E anchor-ckpt-anchor ms insert | 15.812 ms [14.436, 17.071] (13.596, 22.359) n=12 |
| E gap ms insert | 16.466 ms [14.963, 18.627] (8.634, 20.006) n=12 |
| F siblings-ckpt-anchor-ckpt ms insert | 10.257 ms [9.360, 10.996] (4.764, 13.771) n=12 |
| G siblings/siblings-ckpt insert | 0.53x [0.52, 0.54] (0.45, 0.61) n=12 |
| D (siblings-ckpt+2*probe)/v5 mixed | 2.72x [2.67, 2.78] (2.54, 3.08) n=12 |
| E anchor-ckpt-anchor ms mixed | 10.677 ms [10.305, 11.228] (9.842, 14.288) n=12 |
| E gap ms mixed | 11.503 ms [10.851, 11.716] (10.417, 14.067) n=12 |
| F siblings-ckpt-anchor-ckpt ms mixed | 9.902 ms [9.541, 10.225] (6.272, 12.469) n=12 |
| G siblings/siblings-ckpt mixed | 0.58x [0.57, 0.60] (0.52, 0.62) n=12 |
| H open-idle/none medianMs | 9.72x [8.78, 9.88] (8.48, 9.94) n=12 |
| H request-linger/request-linger0 medianMs | 1.19x [1.12, 1.24] (1.08, 1.27) n=12 |
| H request-linger0/none medianMs | 1.85x [1.76, 1.87] (1.59, 2.03) n=12 |
| H open-idle/none latencyMs | 9.88x [9.26, 10.24] (8.31, 11.54) n=12 |
| H request-linger/request-linger0 latencyMs | 1.13x [1.11, 1.21] (0.97, 1.28) n=12 |
| H request-linger0/none latencyMs | 4.87x [4.71, 5.04] (4.10, 6.04) n=12 |
| H open-idle/none p99Ms | 15.05x [14.27, 20.11] (10.10, 29.54) n=12 |
| H request-linger/request-linger0 p99Ms | 1.05x [0.99, 1.09] (0.88, 1.13) n=12 |
| H request-linger0/none p99Ms | 8.49x [7.79, 11.36] (5.44, 15.89) n=12 |
| I 2*probe-plain/v5 read | 0.2525x [0.2513, 0.2541] (0.2109, 0.2591) n=12 |
| I 2*probe-encrypted/v5 read | 0.2530x [0.2512, 0.2543] (0.2229, 0.2753) n=12 |
| J pair linger/linger0 read | 0.30x [0.30, 0.30] (0.28, 0.31) n=12 |
| J pair linger/v5 read | 2.08x [2.05, 2.12] (1.96, 2.29) n=12 |
| J pair linger0/v5 read | 7.06x [6.83, 7.20] (6.48, 7.41) n=12 |
| J pair linger/linger0 insert | 0.98x [0.95, 1.01] (0.85, 1.13) n=12 |
| J pair linger/v5 insert | 3.66x [3.53, 3.84] (3.33, 4.34) n=12 |
| J pair linger0/v5 insert | 3.77x [3.55, 3.99] (3.31, 4.52) n=12 |
| K four linger0/v5 read | 57.53x [56.27, 58.66] (54.43, 59.54) n=12 |
| K four linger/v5 read | 2.35x [2.10, 2.72] (1.87, 2.99) n=12 |
| K four siblings-ckpt/v5 read | 0.11x [0.10, 0.18] (0.06, 0.30) n=12 |
| L threads4/siblings-ckpt one read | 1.71x [1.70, 1.73] (1.25, 2.04) n=12 |
| L threads4/v5 four read | 0.03x [0.03, 0.03] (0.02, 0.03) n=12 |
| K four linger0/v5 insert | 6.63x [6.37, 7.17] (6.27, 26.14) n=12 |
| K four linger/v5 insert | 6.73x [6.49, 6.99] (5.56, 8.44) n=12 |
| K four siblings-ckpt/v5 insert | 4.92x [4.83, 5.20] (4.38, 6.48) n=12 |
| L threads4/siblings-ckpt one insert | 4.24x [4.01, 4.39] (3.86, 4.62) n=12 |
| L threads4/v5 four insert | 4.32x [4.25, 4.50] (3.06, 4.67) n=12 |
| K four linger0/v5 mixed | 6.33x [6.06, 6.40] (5.23, 6.62) n=12 |
| K four linger/v5 mixed | 5.13x [4.80, 5.20] (3.95, 5.46) n=12 |
| K four siblings-ckpt/v5 mixed | 5.17x [5.06, 5.29] (4.54, 5.47) n=12 |
| L threads4/siblings-ckpt one mixed | 5.19x [5.09, 5.28] (4.69, 6.85) n=12 |
| L threads4/v5 four mixed | 3.38x [3.30, 3.51] (2.59, 4.54) n=12 |

| Cell | processes | idle after loop | pair idle after request | peer requests | peer idle after request |
| --- | ---: | ---: | ---: | ---: | ---: |
| four read linger | 48 | 48 | 0 | 0 | 0 |
| one read linger | 12 | 12 | 0 | 0 | 0 |
| pair read pair-linger | 24 | 24 | 2400 | 0 | 0 |
| writer insert writer-open-idle | 24 | 0 | 0 | 12 | 0 |
| writer insert writer-request-linger | 24 | 0 | 0 | 2761 | 117 |
| writer insert writer-request-linger0 | 24 | 0 | 0 | 2489 | 0 |

Excluded samples: 0

## macOS ARM64

| Kind | Scenario | Config | n (excl.) | median ms | p25–p75 | min–max | rep1 / rep2 median |
| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |
| one | read | v5 | 12 (0) | 0.1629 | 0.1387–0.1844 | 0.1281–0.6762 | 0.1801 / 0.1533 |
| one | read | linger0 | 12 (0) | 3.5294 | 2.9536–4.3797 | 2.4908–5.9999 | 3.6348 / 3.5294 |
| one | read | linger | 12 (0) | 0.8937 | 0.6939–1.0482 | 0.5388–2.2572 | 0.9039 / 0.8474 |
| one | read | anchor | 12 (0) | 0.0208 | 0.0197–0.0244 | 0.0189–0.0306 | 0.0212 / 0.0206 |
| one | read | anchor-ckpt | 12 (0) | 0.0210 | 0.0201–0.0249 | 0.0187–0.0363 | 0.0244 / 0.0208 |
| one | read | siblings | 12 (0) | 0.0238 | 0.0225–0.0261 | 0.0215–0.0395 | 0.0257 / 0.0230 |
| one | read | siblings-ckpt | 12 (0) | 0.0249 | 0.0234–0.0255 | 0.0211–0.0528 | 0.0252 / 0.0238 |
| four | read | v5 | 12 (0) | 0.9609 | 0.8432–1.2221 | 0.6245–2.2822 | 0.9013 / 1.2177 |
| four | read | linger0 | 12 (0) | 12.5267 | 8.1480–24.1145 | 5.1632–113.3966 | 8.7618 / 18.6079 |
| four | read | linger | 12 (0) | 4.7514 | 3.3384–5.5238 | 3.2663–7.9314 | 5.2635 / 3.3992 |
| four | read | siblings-ckpt | 12 (0) | 0.3960 | 0.3409–0.4614 | 0.2209–0.8567 | 0.3588 / 0.4029 |
| threads4 | read | threads4-siblings-ckpt | 11 (1) | 0.0891 | 0.0674–0.1369 | 0.0413–0.5754 | 0.0680 / 0.1350 |
| one | insert | v5 | 12 (0) | 1.6774 | 0.9616–1.9987 | 0.7164–3.8023 | 1.5463 / 1.8455 |
| one | insert | linger0 | 12 (0) | 9.7945 | 7.8238–10.8494 | 6.2587–32.8577 | 8.3252 / 10.0547 |
| one | insert | linger | 12 (0) | 8.8817 | 8.1064–10.2755 | 6.2852–12.5366 | 8.4156 / 9.9733 |
| one | insert | anchor | 12 (0) | 1.1098 | 1.0037–1.3207 | 0.6839–2.1471 | 1.0369 / 1.1205 |
| one | insert | anchor-ckpt | 12 (0) | 5.9400 | 4.6718–6.3393 | 3.7338–7.2560 | 5.1175 / 5.9400 |
| one | insert | siblings | 12 (0) | 10.5226 | 8.1317–10.9787 | 6.2697–13.7915 | 10.5226 / 9.8352 |
| one | insert | siblings-ckpt | 12 (0) | 12.3670 | 11.7371–13.4029 | 10.1745–16.9135 | 12.4475 / 12.3670 |
| four | insert | v5 | 12 (0) | 6.2082 | 5.1051–6.4560 | 4.0953–12.4065 | 5.3792 / 6.2785 |
| four | insert | linger0 | 12 (0) | 185.5049 | 160.9260–263.4087 | 16.0212–349.4500 | 175.3267 / 201.2569 |
| four | insert | linger | 12 (0) | 181.1389 | 152.6073–198.4240 | 20.7219–352.5239 | 164.2874 / 187.8808 |
| four | insert | siblings-ckpt | 12 (0) | 65.5904 | 61.7822–69.0334 | 59.2967–88.9892 | 64.4562 / 67.1461 |
| threads4 | insert | threads4-siblings-ckpt | 12 (0) | 83.7346 | 76.2449–85.8460 | 49.7005–90.6462 | 79.5268 / 85.0548 |
| one | mixed | v5 | 12 (0) | 2.5193 | 2.1579–2.9306 | 1.6240–3.7071 | 2.2160 / 2.7459 |
| one | mixed | linger0 | 12 (0) | 8.4999 | 7.9456–11.2439 | 6.5096–12.8683 | 8.0048 / 9.1886 |
| one | mixed | linger | 12 (0) | 9.9688 | 8.3820–11.0201 | 6.3475–12.5918 | 9.4361 / 11.0504 |
| one | mixed | anchor | 12 (0) | 2.4669 | 1.9057–2.6131 | 1.7216–3.7445 | 1.9543 / 2.6112 |
| one | mixed | anchor-ckpt | 12 (0) | 6.2262 | 5.0914–6.8595 | 4.4527–8.5825 | 5.9531 / 6.6626 |
| one | mixed | siblings | 12 (0) | 12.3913 | 11.8321–12.8029 | 7.0504–13.7918 | 11.7172 / 12.7599 |
| one | mixed | siblings-ckpt | 12 (0) | 12.7094 | 12.4232–13.3621 | 9.4312–15.5823 | 12.4730 / 12.9549 |
| four | mixed | v5 | 12 (0) | 14.0987 | 12.0000–17.3642 | 8.7069–24.8271 | 11.9755 / 15.3796 |
| four | mixed | linger0 | 12 (0) | 154.9785 | 77.1249–197.2771 | 19.5989–258.9665 | 162.7709 / 135.6363 |
| four | mixed | linger | 12 (0) | 111.0020 | 90.8997–166.7576 | 21.5465–271.5423 | 111.0020 / 110.8233 |
| four | mixed | siblings-ckpt | 12 (0) | 115.1001 | 108.1419–122.6484 | 86.7597–137.9756 | 108.1941 / 115.7646 |
| threads4 | mixed | threads4-siblings-ckpt | 12 (0) | 87.3765 | 84.3392–90.7126 | 50.3444–94.5459 | 85.6235 / 89.5506 |
| pair | read | pair-v5 | 12 (0) | 0.9383 | 0.8180–0.9592 | 0.5367–1.0783 | 0.8868 / 0.9394 |
| pair | read | pair-linger0 | 12 (0) | 5.1206 | 4.7925–5.4875 | 3.4790–7.3651 | 4.9665 / 5.1206 |
| pair | read | pair-linger | 12 (0) | 2.4893 | 2.1633–2.8141 | 1.8389–3.0119 | 2.2152 / 2.7634 |
| pair | insert | pair-v5 | 12 (0) | 2.7181 | 2.4001–2.8528 | 1.2812–3.8958 | 2.7181 / 2.6306 |
| pair | insert | pair-linger0 | 12 (0) | 10.4970 | 9.9040–11.0186 | 7.5984–22.3527 | 9.8409 / 10.7988 |
| pair | insert | pair-linger | 12 (0) | 10.2951 | 7.5531–12.4891 | 6.4572–17.5059 | 7.8093 / 10.6765 |
| writer | insert | writer-none | 12 (0) | 0.7715 | 0.6368–0.9395 | 0.6079–1.0628 | 0.6726 / 0.9364 |
| writer | insert | writer-none (medianMs) | 12 (0) | 0.6739 | 0.5978–0.8658 | 0.5796–0.9021 | 0.6175 / 0.8678 |
| writer | insert | writer-none (p99Ms) | 12 (0) | 2.2075 | 1.8168–2.7726 | 1.5297–4.3299 | 2.1193 / 2.2391 |
| writer | insert | writer-open-idle | 12 (0) | 45.2794 | 41.4108–47.1337 | 39.8330–56.3562 | 43.0522 / 46.1054 |
| writer | insert | writer-open-idle (medianMs) | 12 (0) | 39.6713 | 38.0605–43.7234 | 37.6205–51.3837 | 39.6713 / 40.6205 |
| writer | insert | writer-open-idle (p99Ms) | 12 (0) | 235.2546 | 215.3458–255.0329 | 200.3338–294.5796 | 219.8100 / 245.4756 |
| writer | insert | writer-request-linger0 | 12 (0) | 2.4823 | 2.4009–2.8824 | 1.3920–4.6420 | 2.4823 / 2.6199 |
| writer | insert | writer-request-linger0 (medianMs) | 12 (0) | 0.6713 | 0.5389–0.7349 | 0.4721–0.8772 | 0.6015 / 0.6977 |
| writer | insert | writer-request-linger0 (p99Ms) | 12 (0) | 63.0929 | 42.0667–95.6059 | 7.1630–158.4287 | 52.0755 / 83.7247 |
| writer | insert | writer-request-linger | 12 (0) | 2.7284 | 2.4088–3.3876 | 1.9895–5.0531 | 2.6345 / 3.0326 |
| writer | insert | writer-request-linger (medianMs) | 12 (0) | 0.7132 | 0.5557–0.8256 | 0.5070–1.0537 | 0.5513 / 0.7765 |
| writer | insert | writer-request-linger (p99Ms) | 12 (0) | 96.0114 | 67.1453–119.1349 | 23.3092–158.7667 | 86.6871 / 107.6371 |
| probe | probe | probe-plain | 12 (0) | 0.0225 | 0.0208–0.0247 | 0.0195–0.0266 | 0.0237 / 0.0216 |
| probe | probe | probe-plain (medianMs) | 12 (0) | 0.0210 | 0.0192–0.0214 | 0.0190–0.0224 | 0.0212 / 0.0202 |
| probe | probe | probe-plain (p99Ms) | 12 (0) | 0.0356 | 0.0299–0.0667 | 0.0241–0.1093 | 0.0538 / 0.0318 |
| probe | probe | probe-encrypted | 12 (0) | 0.0228 | 0.0214–0.0235 | 0.0197–0.0266 | 0.0232 / 0.0223 |
| probe | probe | probe-encrypted (medianMs) | 12 (0) | 0.0209 | 0.0201–0.0212 | 0.0190–0.0217 | 0.0210 / 0.0207 |
| probe | probe | probe-encrypted (p99Ms) | 12 (0) | 0.0347 | 0.0269–0.0545 | 0.0244–0.1370 | 0.0364 / 0.0324 |

| Comparison (paired by round) | median [p25, p75] (min, max) |
| --- | --- |
| A linger/v5 read | 5.14x [3.93, 6.36] (1.21, 11.94) n=12 |
| A linger0/v5 read | 21.39x [18.19, 27.31] (4.83, 38.00) n=12 |
| anchor/v5 read | 0.14x [0.11, 0.15] (0.04, 0.22) n=12 |
| A linger/v5 insert | 5.90x [5.40, 8.64] (2.10, 10.47) n=12 |
| A linger0/v5 insert | 6.46x [5.69, 8.32] (4.11, 10.33) n=12 |
| anchor/v5 insert | 0.84x [0.61, 0.99] (0.20, 1.31) n=12 |
| A linger/v5 mixed | 3.82x [3.32, 4.25] (2.39, 5.31) n=12 |
| A linger0/v5 mixed | 3.70x [3.23, 4.04] (2.25, 5.27) n=12 |
| anchor/v5 mixed | 0.93x [0.85, 1.08] (0.68, 1.25) n=12 |
| B linger/linger0 insert | 1.01x [0.88, 1.08] (0.24, 1.22) n=12 |
| B linger/linger0 mixed | 0.99x [0.92, 1.15] (0.85, 1.36) n=12 |
| B linger/linger0 read | 0.25x [0.23, 0.28] (0.16, 0.39) n=12 |
| C (anchor+2*probe-plain)/v5 read | 0.43x [0.36, 0.48] (0.10, 0.52) n=12 |
| C (anchor+2*probe-encrypted)/v5 read | 0.42x [0.37, 0.49] (0.10, 0.50) n=12 |
| D (siblings-ckpt+2*probe)/v5 insert | 7.77x [6.54, 11.16] (4.46, 16.39) n=12 |
| E anchor-ckpt-anchor ms insert | 4.457 ms [3.486, 5.154] (2.414, 6.493) n=12 |
| E gap ms insert | 10.450 ms [10.011, 10.853] (8.806, 12.154) n=12 |
| F siblings-ckpt-anchor-ckpt ms insert | 7.165 ms [6.436, 8.391] (3.476, 9.926) n=12 |
| G siblings/siblings-ckpt insert | 0.78x [0.68, 0.88] (0.52, 0.98) n=12 |
| D (siblings-ckpt+2*probe)/v5 mixed | 5.33x [4.12, 5.82] (3.35, 7.61) n=12 |
| E anchor-ckpt-anchor ms mixed | 3.936 ms [3.200, 4.100] (2.182, 4.838) n=12 |
| E gap ms mixed | 9.358 ms [8.846, 9.904] (5.236, 10.435) n=12 |
| F siblings-ckpt-anchor-ckpt ms mixed | 6.966 ms [6.468, 7.379] (3.421, 8.033) n=12 |
| G siblings/siblings-ckpt mixed | 0.97x [0.84, 1.00] (0.57, 1.06) n=12 |
| H open-idle/none medianMs | 62.05x [50.16, 64.91] (43.48, 70.55) n=12 |
| H request-linger/request-linger0 medianMs | 1.13x [0.99, 1.22] (0.64, 2.08) n=12 |
| H request-linger0/none medianMs | 0.87x [0.76, 1.02] (0.67, 1.21) n=12 |
| H open-idle/none latencyMs | 60.20x [51.21, 65.99] (43.86, 70.36) n=12 |
| H request-linger/request-linger0 latencyMs | 1.15x [0.99, 1.32] (0.53, 1.84) n=12 |
| H request-linger0/none latencyMs | 3.56x [2.60, 3.97] (2.21, 4.37) n=12 |
| H open-idle/none p99Ms | 102.17x [86.12, 128.68] (59.90, 141.38) n=12 |
| H request-linger/request-linger0 p99Ms | 1.57x [0.96, 2.37] (0.21, 6.23) n=12 |
| H request-linger0/none p99Ms | 30.96x [16.19, 42.61] (3.51, 50.37) n=12 |
| I 2*probe-plain/v5 read | 0.2818x [0.2468, 0.3089] (0.0672, 0.3658) n=12 |
| I 2*probe-encrypted/v5 read | 0.2744x [0.2493, 0.3344] (0.0626, 0.3578) n=12 |
| J pair linger/linger0 read | 0.51x [0.45, 0.56] (0.25, 0.63) n=12 |
| J pair linger/v5 read | 2.69x [2.51, 2.91] (1.86, 5.23) n=12 |
| J pair linger0/v5 read | 5.47x [5.29, 7.57] (3.68, 8.84) n=12 |
| J pair linger/linger0 insert | 0.90x [0.80, 1.05] (0.70, 1.24) n=12 |
| J pair linger/v5 insert | 4.08x [2.88, 4.70] (2.31, 6.16) n=12 |
| J pair linger0/v5 insert | 3.93x [3.53, 5.11] (2.75, 8.45) n=12 |
| K four linger0/v5 read | 10.48x [7.95, 19.95] (6.44, 120.64) n=12 |
| K four linger/v5 read | 4.59x [3.64, 5.44] (1.51, 9.35) n=12 |
| K four siblings-ckpt/v5 read | 0.40x [0.29, 0.48] (0.22, 0.76) n=12 |
| L threads4/siblings-ckpt one read | 3.58x [2.92, 5.60] (1.41, 10.89) n=11 |
| L threads4/v5 four read | 0.08x [0.06, 0.11] (0.04, 0.67) n=11 |
| K four linger0/v5 insert | 31.01x [26.74, 42.56] (3.56, 51.36) n=12 |
| K four linger/v5 insert | 30.06x [24.91, 33.12] (4.60, 51.31) n=12 |
| K four siblings-ckpt/v5 insert | 11.16x [10.14, 12.22] (7.17, 15.69) n=12 |
| L threads4/siblings-ckpt one insert | 6.45x [5.05, 7.23] (4.79, 7.66) n=12 |
| L threads4/v5 four insert | 13.50x [13.06, 16.35] (6.16, 19.90) n=12 |
| K four linger0/v5 mixed | 10.59x [3.80, 13.03] (1.36, 16.28) n=12 |
| K four linger/v5 mixed | 8.49x [6.06, 12.03] (1.50, 19.61) n=12 |
| K four siblings-ckpt/v5 mixed | 7.94x [6.70, 8.67] (5.48, 11.99) n=12 |
| L threads4/siblings-ckpt one mixed | 6.75x [6.06, 7.06] (4.92, 7.75) n=12 |
| L threads4/v5 four mixed | 5.83x [4.42, 6.92] (3.42, 9.97) n=12 |

| Cell | processes | idle after loop | pair idle after request | peer requests | peer idle after request |
| --- | ---: | ---: | ---: | ---: | ---: |
| four read linger | 48 | 48 | 0 | 0 | 0 |
| one read linger | 12 | 12 | 0 | 0 | 0 |
| pair read pair-linger | 24 | 24 | 2400 | 0 | 0 |
| writer insert writer-open-idle | 24 | 0 | 0 | 12 | 0 |
| writer insert writer-request-linger | 24 | 0 | 0 | 222 | 51 |
| writer insert writer-request-linger0 | 24 | 0 | 0 | 210 | 0 |

Excluded samples: 1
- 2/2 threads4 read threads4-siblings-ckpt: worker failed before barrier

