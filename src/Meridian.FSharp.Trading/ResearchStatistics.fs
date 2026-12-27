namespace Meridian.FSharp.Trading

open System
open System.Collections.Generic
open System.Numerics
open System.Threading
open Meridian.FSharp.Pricing

[<Struct>]
type SampleShape =
    { Sharpe: double
      Skewness: double
      Kurtosis: double }

[<Struct>]
type CrossValidation =
    { Used: int
      Skipped: int
      Splits: int
      Probability: double
      LossProbability: double
      MedianLogit: double
      TrainingSharpe: double
      TestSharpe: double }

[<Struct>]
type MeanInference =
    { Mean: double
      Lower: double
      Upper: double
      TwoSidedPValue: double
      Confidence: double
      Observations: int
      Replications: int
      BlockLength: int
      Seed: int }

/// Probabilistic and deflated Sharpe and combinatorially symmetric cross-validation
/// use per-period ratios, sample volatility, and raw (non-excess) kurtosis.
[<RequireQualifiedAccess>]
module ResearchStatistics =
    [<Literal>]
    let MaxPartitions = 16

    let private finite value = if Double.IsFinite value then Nullable(value) else Nullable()

    let ProbabilisticSharpe (sharpe: double, benchmark: double, observations: int, skew: double, kurtosis: double) =
        let variance = 1.0 - skew * sharpe + (kurtosis - 1.0) / 4.0 * sharpe * sharpe
        if observations < 2 || variance <= 0.0 || not (Double.IsFinite variance && Double.IsFinite benchmark) then Nullable()
        else finite (Normal.cdf ((sharpe - benchmark) * sqrt (float (observations - 1)) / sqrt variance))

    let ExpectedMaximumSharpe (trials: int, variance: double) =
        let euler = 0.5772156649015329
        if trials < 2 || variance <= 0.0 || not (Double.IsFinite variance) then Nullable()
        else
            // Use symmetry to avoid subtracting a small tail from one.
            let expected =
                -(1.0 - euler) * Normal.quantile(1.0 / float trials)
                - euler * Normal.quantile(1.0 / (float trials * Math.E))
            finite (sqrt variance * expected)

    let SampleVariance (observations: IReadOnlyList<double>) =
        ArgumentNullException.ThrowIfNull observations
        if observations.Count < 2 then Nullable()
        else
            let mutable mean, squares = 0.0, 0.0
            for i = 0 to observations.Count - 1 do
                let value = observations[i]
                let diff = value - mean
                mean <- mean + diff / float (i + 1)
                squares <- squares + diff * (value - mean)
            finite (squares / float (observations.Count - 1))

    // Specialize the indexed loops for arrays without copying caller-owned observations.
    let inline private shape (count: int) (read: int -> double) =
        let n = double count
        let mutable total = 0.0
        for i = 0 to count - 1 do total <- total + read i
        let mean = total / n
        let mutable m2, m3, m4 = 0.0, 0.0, 0.0
        for i = 0 to count - 1 do
            let d = read i - mean
            m2 <- m2 + d * d
            m3 <- m3 + d * d * d
            m4 <- m4 + d * d * d * d
        let deviation = sqrt (m2 / (n - 1.0))
        let variance = m2 / n
        if not (deviation > 1e-12 && Double.IsFinite m4) then Nullable()
        else
            let sharpe = mean / deviation
            let skew = m3 / n / Math.Pow(variance, 1.5)
            let kurtosis = m4 / n / (variance * variance)
            if Double.IsFinite sharpe && Double.IsFinite skew && Double.IsFinite kurtosis then
                Nullable { Sharpe = sharpe; Skewness = skew; Kurtosis = kurtosis }
            else Nullable()

    let Describe (observations: IReadOnlyList<double>) =
        ArgumentNullException.ThrowIfNull observations
        if observations.Count < 2 then Nullable()
        else
            match observations with
            | :? (double array) as values -> shape values.Length (fun i -> values[i])
            | _ -> shape observations.Count (fun i -> observations[i])

    // Center each block before merging. E[x^2] - E[x]^2 loses the variance of low-noise returns.
    [<Struct>]
    type private Block =
        { Mean: double
          Squares: double }
        member x.Combine(other: Block, count: int, size: int) =
            let d = other.Mean - x.Mean
            let adjustment = d / float (count + 1)
            { Mean = x.Mean + adjustment
              Squares = x.Squares + other.Squares + d * adjustment * float count * float size }
        member x.Sharpe(observations: int) =
            if observations < 2 || x.Squares <= 1e-24 * float (observations - 1) then 0.0
            else x.Mean / sqrt (x.Squares / float (observations - 1))

    let private validate (trials: IReadOnlyList<IReadOnlyList<double>>) partitions =
        if trials.Count < 2 || partitions < 2 || partitions % 2 <> 0 || partitions > MaxPartitions || isNull trials[0] then false
        else
            let n = trials[0].Count
            n >= partitions && trials |> Seq.forall (fun series ->
                not (isNull series) && series.Count = n && series |> Seq.forall Double.IsFinite)

    /// Choose half of contiguous blocks for training and use the complement for testing.
    /// Stable ties choose the earliest trial in training and the midrank in testing.
    let Overfitting (trials: IReadOnlyList<IReadOnlyList<double>>, partitions: int) =
        ArgumentNullException.ThrowIfNull trials
        if not (validate trials partitions) then Nullable()
        else
            let n = trials[0].Count
            let size, skip = n / partitions, n % partitions
            let half = partitions / 2
            let blocks = Array.zeroCreate<Block> (partitions * trials.Count)
            let mutable valid = true
            for j = 0 to trials.Count - 1 do
                let series = trials[j]
                for k = 0 to partitions - 1 do
                    let mutable block = Unchecked.defaultof<Block>
                    for i = 0 to size - 1 do
                        let value = series[skip + k * size + i]
                        block <- block.Combine({ Mean = value; Squares = 0.0 }, i, 1)
                    blocks[j * partitions + k] <- block
                    valid <- valid && Double.IsFinite block.Squares

            // Two complementary halves can reuse one pair of score vectors.
            let training, test = Array.zeroCreate trials.Count, Array.zeroCreate trials.Count
            let logits = ResizeArray<double>()
            let mutable overfit, losses = 0, 0
            let mutable trainTotal, testTotal = 0.0, 0.0
            let score (inside: double array) (outside: double array) =
                let mutable chosen = 0
                for j = 1 to inside.Length - 1 do
                    if inside[j] > inside[chosen] then chosen <- j
                let selected = outside[chosen]
                let mutable below, tied = 0, 0
                for value in outside do
                    if value < selected then below <- below + 1
                    elif value = selected then tied <- tied + 1
                let rank = (float below + float (tied + 1) / 2.0) / (float trials.Count + 1.0)
                logits.Add(log (rank / (1.0 - rank)))
                if rank <= 0.5 then overfit <- overfit + 1
                if selected < 0.0 then losses <- losses + 1
                trainTotal <- trainTotal + inside[chosen]
                testTotal <- testTotal + selected

            for mask = 1 to (1 <<< (partitions - 1)) - 1 do
                if BitOperations.PopCount(uint32 mask) = half then
                    for j = 0 to trials.Count - 1 do
                        let mutable a, b = Unchecked.defaultof<Block>, Unchecked.defaultof<Block>
                        let mutable count = 0
                        for k = 0 to partitions - 1 do
                            let block = blocks[j * partitions + k]
                            if mask &&& (1 <<< k) <> 0 then
                                a <- a.Combine(block, count, size)
                                count <- count + 1
                            else b <- b.Combine(block, k - count, size)
                        training[j] <- a.Sharpe(half * size)
                        test[j] <- b.Sharpe(half * size)
                        valid <- valid && Double.IsFinite a.Squares && Double.IsFinite b.Squares
                    score training test
                    score test training
            if not valid || not (Double.IsFinite trainTotal && Double.IsFinite testTotal) then Nullable()
            else
                logits.Sort()
                let middle = logits.Count / 2
                let splits = double logits.Count
                Nullable
                    { Used = n - skip; Skipped = skip; Splits = logits.Count
                      Probability = float overfit / splits; LossProbability = float losses / splits
                      MedianLogit = (logits[middle-1] + logits[middle]) / 2.0
                      TrainingSharpe = trainTotal / splits; TestSharpe = testTotal / splits }

    /// Seeded circular moving-block bootstrap of a mean and a two-sided centered
    /// null test. A block of one is ordinary independent resampling.
    let BootstrapMean (values: IReadOnlyList<double>, confidence: double, replications: int, blockLength: int,
                       seed: int, cancellationToken: CancellationToken) =
        ArgumentNullException.ThrowIfNull values
        let n = values.Count
        if n < 2 || blockLength < 1 || blockLength >= n then
            invalidArg (nameof blockLength) "Expected a block shorter than the sample and at least one observation long."
        if replications < 2 || replications > 1000000 then invalidArg (nameof replications) "Use 2 to 1000000 replications."
        if not (confidence > 0.0 && confidence < 1.0) then invalidArg (nameof confidence) "Expected confidence in (0, 1)."
        cancellationToken.ThrowIfCancellationRequested()
        let sample = Array.init n (fun i ->
            let x = values[i]
            if not (Double.IsFinite x) then invalidArg (nameof values) "Expected finite observations."
            x)
        let mean = Array.average sample
        let means = Array.zeroCreate replications
        let random = Random(seed)
        let mutable extreme = 0
        for j = 0 to replications - 1 do
            cancellationToken.ThrowIfCancellationRequested()
            let mutable remaining, total = n, 0.0
            while remaining > 0 do
                let start = random.Next n
                let take = min remaining blockLength
                for offset = 0 to take - 1 do
                    total <- total + sample[(start + offset) % n]
                remaining <- remaining - take
            if not (Double.IsFinite total && Double.IsFinite mean) then raise (ArithmeticException("Bootstrap sum overflow."))
            means[j] <- total / float n
            if abs (means[j] - mean) >= abs mean then extreme <- extreme + 1
        Array.Sort means
        let percentile p =
            let position = p * float (replications - 1)
            let lo = int position
            let fraction = position - float lo
            means[lo] * (1.0 - fraction) + means[min (lo + 1) (replications - 1)] * fraction
        let tail = (1.0 - confidence) / 2.0
        { Mean = mean; Lower = percentile tail; Upper = percentile (1.0 - tail)
          TwoSidedPValue = float (extreme + 1) / float (replications + 1)
          Confidence = confidence; Observations = n; Replications = replications; BlockLength = blockLength; Seed = seed }
