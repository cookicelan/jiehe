# 2026-6-4 OK-only model inference summary

- Target data root: `E:\李\BRC公司记录\公司安排\捷和电机测试\2026-6-4采集`
- Target TDMS file count: 206
- Target motor sample count: 105
- Scored motor sample count: 105
- OK sample count: 56
- NG sample count: 49
- Model path: `ok_only_anomaly_results\ok_only_reference_model.joblib`
- Model split mode: unknown_batch_ok_first_60_percent
- Training data root: `E:\李\BRC公司记录\公司安排\捷和电机测试\PCA_OK测试样本`

## Score statistics

- OK median final_score: 20.882888
- NG median final_score: 19.001654
- OK mean final_score: 18.843051
- NG mean final_score: 18.372759

## Threshold report

- P95=3.1132695: OK_false_reject=1, NG_detection=1, AUC=0.4854
- P97_5=3.1961428: OK_false_reject=1, NG_detection=1, AUC=0.4854
- P99=7.00449: OK_false_reject=0.857, NG_detection=0.98, AUC=0.4854
- P99_5=8.3271587: OK_false_reject=0.768, NG_detection=0.918, AUC=0.4854

## Highest scoring samples

- NG0604-10 label=NG final_score=40.634418 source=reverse
- OK0604-03( 第三轮) label=OK final_score=37.654637 source=reverse
- OK0604-04(2nd) label=OK final_score=36.388355 source=reverse
- NG0604-10(挑出来的) label=NG final_score=35.020751 source=reverse
- OK0604-21 label=OK final_score=35.01109 source=reverse
- OK0604-24 label=OK final_score=34.541818 source=reverse
- test label=NG final_score=33.269773 source=reverse
- OK0604-02( 第三轮) label=OK final_score=32.730412 source=reverse
- NG0604-03(第三轮NG里面很不明显的) label=NG final_score=32.001948 source=reverse
- OK0604-05( 第三轮 轻微异音) label=OK final_score=31.706393 source=reverse
- NG0604-08 label=NG final_score=31.442647 source=forward
- OK0604-test label=OK final_score=31.075477 source=reverse
- OK0604-09 label=OK final_score=30.373386 source=reverse
- OK0604-02 label=OK final_score=30.246603 source=reverse
- OK0604-08 label=OK final_score=30.049075 source=reverse
- NG0604-4(挑出来的 明显判错) label=NG final_score=29.704395 source=reverse
- OK0604-04(3rd) label=OK final_score=29.475928 source=reverse
- NG0604-02 label=NG final_score=28.000039 source=forward
- OK0604-06 label=OK final_score=26.654774 source=reverse
- NG0604-06(第三轮NG里面很不明显的) label=NG final_score=26.622451 source=reverse
