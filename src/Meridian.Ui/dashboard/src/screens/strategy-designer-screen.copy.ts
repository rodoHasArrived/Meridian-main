/** Operator-facing copy for the Strategy Designer that the rendered screen and its tests share. */

/**
 * Why a Designer backtest cannot be promoted today. The host marks every Designer backtest as
 * simulated, because a stored bar's provider name does not prove where the bar came from, and
 * promotion refuses simulated results.
 */
export const DESIGNER_PROMOTION_NOTICE =
  "Meridian marks every Designer backtest as simulated, because the origin of the stored prices it replays is not independently verified. Promotion refuses simulated results, so use these runs to develop and compare a design.";
