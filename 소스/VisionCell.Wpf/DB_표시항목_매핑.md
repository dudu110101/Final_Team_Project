# 제품 이력 표시와 DB 항목

첨부된 `DB_테이블_정리.pdf`의 항목 의미에 맞춘 화면 매핑입니다. 현재 문서 폴더의 검사 이력은 기존 로컬 보관 파일이며, 중앙 서버의 19개 테이블을 대체하지 않습니다.

| 화면 | DB 문서의 대응 항목 | 표시 방식 |
|---|---|---|
| 시각 | inspections.finished_at | 검사 완료 시각. 중앙 서버 UTC 시각을 사용할 때는 한국 시간으로 변환 |
| 제품 ID | products.product_id / inspections.product_id | 제품의 고유 식별자. 별도 QR 표시 열 없음 |
| 외관 | inspection_results의 HOLE_PRESENT, HOLE_SIZE, TOOTH_COUNT, FOREIGN_OBJECT | 정상 또는 외관 불량 사유 |
| 높이 | inspection_results.item_code = THICKNESS | OK는 정상, NG는 기준 대비 단차 ±0.00 mm |
| 종합 판정 | inspections.final_result | 항목 결과를 종합한 정상/불량. 기존 기록의 종합 판정 유지 |
| 처리 위치 | loading_records.slot_number + pallet_cycles.pallet_id 또는 reject_records | 팔레트·칸 또는 불량 수거함 |

문서의 `products.qr_number`는 제품 ID가 아니라 팔레트 슬롯 번호 1~6입니다. 슬롯 정보는 처리 위치에 유지합니다. 로컬 보관용 `history.qr`는 이전 파일 호환을 위해 남겨 두며 새 기록에서는 제품 ID와 같은 값을 사용합니다. 이 로컬 열을 중앙 서버의 `qr_number`에 보내면 안 됩니다.

높이는 실제 높이(두께) 측정값에서 기준 높이를 뺀 값입니다. +는 높음, -는 낮음입니다. 허용 상한·하한과 기준 높이는 서로 다른 개념이므로 구분해 보관합니다. THICKNESS 항목의 결과가 없으면 미측정, FAILED는 측정 실패, NOT_APPLICABLE은 해당 없음으로 표시합니다. 실제 측정값이 없는 라이브 채널에는 모의 높이를 만들어 표시하지 않습니다.

이전 기록의 `source=MOCK` 값은 실검사 집계에서 제외합니다.

Excel·PDF 표는 시각, 제품 ID, 외관, 높이, 종합 판정, 처리 위치의 여섯 열입니다. 원시 측정값과 기준값은 원본 SQLite에 보관하며, Excel만 있는 경우에도 표시된 정상/단차 값을 그대로 조회합니다. 이전 QR 열이 있는 Excel도 읽을 수 있으며 높이 정보가 없으면 미측정으로 표시합니다.
