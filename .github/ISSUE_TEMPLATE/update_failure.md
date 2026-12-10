---
name: An update fails and the scan doesn't explain it
about: Help teach NyxRepair a new kind of servicing failure
labels: new check
---

**The update or feature that fails, and its error code**

**What the scan found** (Save report on the Scan page, or `nyxrepair-cli scan --out report.txt`)

**Logs**

Run *Collect logs* on the Tools page (or `nyxrepair-cli collect-logs`) right after the failure and
attach the zip. CBS rolls its log over quickly, so sooner is better.
