# LEAN indicator test vectors

These files are copied from QuantConnect LEAN's `Tests/TestData` directory at commit
`8d37eb82315f2c806a82cf467a72e335c78bdda8`
(<https://github.com/QuantConnect/Lean/tree/8d37eb82315f2c806a82cf467a72e335c78bdda8/Tests/TestData>).
LEAN is licensed under the Apache License, Version 2.0; Copyright 2014 QuantConnect Corporation.
The license text ships with Meridian in `src/Meridian.Backtesting/THIRD-PARTY-NOTICES.LEAN.txt`.

| File | Upstream test | Change |
|---|---|---|
| `spy_mass_index_25.txt` | `MassIndexTests` | Unmodified |
| `spy_with_kst.csv` | `KnowSureThingTests` | Unmodified |
| `spy_with_rsv.csv` | `RogersSatchellVolatilityTests` | Unmodified |
| `spy_with_ibs.csv` | `InternalBarStrengthTests` | Unmodified |
| `spy_natr.txt` | `NormalizedAverageTrueRangeTests` | Unmodified |
| `arms_data.txt` | `ArmsIndexTests`, `AdvanceDeclineRatioTests`, `AdvanceDeclineRatioVolumeTests`, `AdvanceDeclineDifferenceTests` | Unmodified |
| `spy_tsf.csv` | `TimeSeriesForecastTests` | Truncated to the header and first 400 rows (upstream has 5,849) |
| `spy_tdd.csv` | `TargetDownsideDeviationTests` | Truncated to the header and first 400 rows (upstream has 5,849) |

They are regression inputs only. They are historical SPY and large-cap prices as LEAN publishes
them; they are not Meridian market data and are never loaded outside tests. `LeanIndicatorParityTests`
replays them with LEAN's comparison rule: once the Meridian port has a value and the file has an
expected value, the two must agree within LEAN's tolerance (1e-3 absolute unless the upstream test
uses a different one). To upgrade, copy the files from the new pinned commit and rerun those tests.
