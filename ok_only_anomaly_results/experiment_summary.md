# OK-only vibration anomaly experiment summary

## Experiment design

- This experiment uses the motor sample as the unit, not the individual TDMS file.
- Forward and reverse TDMS files are treated as two directions of the same motor.
- Training uses only OK motor samples from batch1 when batch1 exists.
- If batch1 is absent, unknown_batch OK samples are sorted by sample_id and the first 60% are used as a temporary training split.
- Forward and reverse windows from training OK motors both enter the OK reference library.
- During inference, forward and reverse anomaly scores are calculated separately.
- The final motor score is max(forward_score, reverse_score).
- This max rule is used because an abnormal sound in either direction should mark the motor as risky; averaging could dilute one-direction anomalies.
- The script reads the first usable numeric TDMS channel and records the used group/channel for inspection.

## Counts

- Split mode: unknown_batch_ok_first_60_percent
- Training OK motor count: 42
- Test/generalization OK motor count: 27
- NG motor count: 0
- Scored motor count: 69
- Scored window count: 3151
- PCA components: 10
- Mahalanobis enabled: True

## Thresholds

- P95: 3.1132695
- P97_5: 3.1961428
- P99: 7.00449
- P99_5: 8.3271587

## Threshold performance

- P95: OK_false_reject=0.246, NG_detection=nan, confusion OK->OK/OK->NG/NG->OK/NG->NG = 52/17/0/0, AUC=N/A
- P97_5: OK_false_reject=0.217, NG_detection=nan, confusion OK->OK/OK->NG/NG->OK/NG->NG = 54/15/0/0, AUC=N/A
- P99: OK_false_reject=0.029, NG_detection=nan, confusion OK->OK/OK->NG/NG->OK/NG->NG = 67/2/0/0, AUC=N/A
- P99_5: OK_false_reject=0.029, NG_detection=nan, confusion OK->OK/OK->NG/NG->OK/NG->NG = 67/2/0/0, AUC=N/A

## Main observations

- OK median final_score: 1.8830998
- NG median final_score: N/A
- NG vs OK: Cannot judge because OK or NG scores are missing.
- OK batch drift check: No batch1 OK score distribution is available for drift comparison.
- Recommended threshold: P99

## Top 10 highest scoring motors

- 33 label=OK batch=unknown_batch final_score=9.6498275 source=reverse
- 59 label=OK batch=unknown_batch final_score=8.4261836 source=forward
- 55 label=OK batch=unknown_batch final_score=6.9821089 source=reverse
- 53 label=OK batch=unknown_batch final_score=5.7177608 source=forward
- 56 label=OK batch=unknown_batch final_score=5.5106182 source=reverse
- 41 label=OK batch=unknown_batch final_score=5.2613595 source=reverse
- 9 label=OK batch=unknown_batch final_score=4.8892255 source=reverse
- 50 label=OK batch=unknown_batch final_score=4.7668129 source=forward
- 44 label=OK batch=unknown_batch final_score=4.6433669 source=forward
- 57 label=OK batch=unknown_batch final_score=3.8600419 source=forward

## Main anomalous windows for high-score motors

- 33 reverse 0.000-0.250s score=11.652648 features=spectral_flatness:26.9;spectral_entropy:3.35;envelope_crest_factor:2.69;crest_factor:2.12;impulse_factor:2.08
- 33 reverse 0.125-0.375s score=9.188934 features=spectral_flatness:23.2;spectral_entropy:3.14;band_energy_12000_20000:1.52;shape_factor:1.38;kurtosis:1.24
- 59 forward 0.250-0.500s score=8.9781549 features=band_energy_700_950:23;band_energy_500_1000:13.8;std:2.5;envelope_rms:2.5;rms:2.5
- 59 forward 0.125-0.375s score=8.2082248 features=band_energy_700_950:24;band_energy_500_1000:14.5;std:2.51;envelope_rms:2.51;rms:2.51
- 59 forward 0.000-0.250s score=7.8827182 features=band_energy_700_950:24.8;band_energy_500_1000:15;peak_amp:2.6;std:2.56;rms:2.56
- 59 forward 0.375-0.625s score=7.7543785 features=band_energy_700_950:24.7;band_energy_500_1000:14.9;std:2.48;envelope_rms:2.48;rms:2.48
- 9 reverse 2.625-2.875s score=7.4631974 features=spectral_flatness:14.3;spectral_entropy:2.78;band_energy_12000_20000:2.24;band_energy_700_950:1.91;band_energy_500_1000:1.26
- 59 forward 0.500-0.750s score=7.4129821 features=band_energy_700_950:25.2;band_energy_500_1000:15.2;std:2.48;envelope_rms:2.48;rms:2.48
- 59 forward 1.000-1.250s score=7.3895029 features=band_energy_700_950:25;band_energy_500_1000:15.1;std:2.42;envelope_rms:2.42;rms:2.42
- 59 forward 2.750-3.000s score=7.0773648 features=band_energy_700_950:26.8;band_energy_500_1000:16.2;peak_to_peak:2.53;peak_abs:2.45;std:2.45
- 55 reverse 2.625-2.875s score=7.0400067 features=band_energy_700_950:12.6;band_energy_500_1000:7.61;peak_amp:2.35;shape_factor:1.62;mean_abs:1.46
- 59 forward 1.875-2.125s score=7.0230265 features=band_energy_700_950:26;band_energy_500_1000:15.7;std:2.46;envelope_rms:2.46;rms:2.46
- 41 reverse 2.375-2.625s score=6.9651523 features=spectral_flatness:14.6;spectral_entropy:2.82;band_energy_12000_20000:1.21;peak_to_peak:0.658;std:0.607
- 55 reverse 2.375-2.625s score=6.9632543 features=band_energy_700_950:12.5;band_energy_500_1000:7.59;peak_amp:2.36;shape_factor:1.6;mean_abs:1.44
- 59 forward 0.625-0.875s score=6.9501598 features=band_energy_700_950:26.5;band_energy_500_1000:16;peak_amp:2.55;std:2.51;envelope_rms:2.51
- 59 forward 2.625-2.875s score=6.8690337 features=band_energy_700_950:26.2;band_energy_500_1000:15.8;std:2.44;envelope_rms:2.44;rms:2.44
- 59 forward 1.750-2.000s score=6.8609833 features=band_energy_700_950:25.9;band_energy_500_1000:15.6;std:2.41;envelope_rms:2.41;rms:2.41
- 55 reverse 2.500-2.750s score=6.8589763 features=band_energy_700_950:12.4;band_energy_500_1000:7.52;peak_amp:2.38;shape_factor:1.64;mean_abs:1.44
- 59 forward 1.125-1.375s score=6.8571836 features=band_energy_700_950:26.1;band_energy_500_1000:15.8;std:2.41;envelope_rms:2.41;rms:2.41
- 59 forward 2.000-2.250s score=6.7477639 features=band_energy_700_950:26.9;band_energy_500_1000:16.3;std:2.49;envelope_rms:2.49;rms:2.49
