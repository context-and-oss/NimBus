import { describe, expect, it } from "vitest";
import {
  assessmentHeadline, changeVerdict, composeGuidance, confidenceLabel, FAILURE_CATEGORIES, GUIDANCE_MEANING, retryVerdict, SAMPLE_FAILURES,
} from "./failure-classification";

describe("assessment wording", () => {
  it("says what the signals mean when the category is uncertain", () => {
    expect(assessmentHeadline({ guidance: "Uncertain", retryLikelihood: 0.05, changeRequiredLikelihood: 0.9 }))
      .toBe("Sending it again unchanged will probably fail. Something likely has to change first, but the cause is not clear.");
    expect(assessmentHeadline({ guidance: "Uncertain", retryLikelihood: 0.8, changeRequiredLikelihood: 0.5 }))
      .toBe("Sending it again unchanged will probably work. The cause is not clear.");
  });

  it("keeps the uncertain guidance's own text when the signals say nothing either way", () => {
    expect(assessmentHeadline({ guidance: "Uncertain", retryLikelihood: 0.5, changeRequiredLikelihood: 0.5 }))
      .toBe(GUIDANCE_MEANING.Uncertain);
  });

  it("uses the guidance's own text once the cause is identified", () => {
    expect(assessmentHeadline({ guidance: "RetryMayHelp", retryLikelihood: 0.9, changeRequiredLikelihood: 0.1 }))
      .toBe(GUIDANCE_MEANING.RetryMayHelp);
    expect(assessmentHeadline({ guidance: "SomethingNew", retryLikelihood: 0.9, changeRequiredLikelihood: 0.1 })).toBeUndefined();
  });

  it("puts likelihoods into words", () => {
    expect(retryVerdict(0.05)).toBe("Very unlikely to help");
    expect(retryVerdict(0.5)).toBe("Might help");
    expect(retryVerdict(0.9)).toBe("Very likely to help");
    expect(changeVerdict(0.9)).toBe("Very likely");
    expect(changeVerdict(0.3)).toBe("Unlikely");
  });

  it("calls a confidence below the default minimum low", () => {
    expect(confidenceLabel(0.5)).toEqual({ text: "50% · low confidence", low: true });
    expect(confidenceLabel(0.6)).toEqual({ text: "60% · moderate confidence", low: false });
    expect(confidenceLabel(0.85)).toEqual({ text: "85% · high confidence", low: false });
  });
});

const defaults = { minimumCategoryConfidence: 0.6, retryLikely: 0.75, changeRequired: 0.75 };
const signals = { category: "transient_dependency", categoryConfidence: 0.9, retryLikelihood: 0.9, changeRequiredLikelihood: 0.9 };

describe("composeGuidance", () => {
  it("returns Uncertain below the minimum category confidence, before any other rule", () => {
    expect(composeGuidance({ ...signals, categoryConfidence: 0.59 }, defaults)).toEqual({ rule: 0, guidance: "Uncertain" });
  });

  it("returns RetryMayHelp only for a transient dependency at or above the retry threshold", () => {
    expect(composeGuidance({ ...signals, retryLikelihood: 0.75 }, defaults).guidance).toBe("RetryMayHelp");
    expect(composeGuidance({ ...signals, category: "business_rule" }, defaults).guidance).toBe("ChangeLikelyRequired");
  });

  it("returns ChangeLikelyRequired at or above the change threshold", () => {
    expect(composeGuidance({ ...signals, retryLikelihood: 0.74, changeRequiredLikelihood: 0.75 }, defaults))
      .toEqual({ rule: 2, guidance: "ChangeLikelyRequired" });
  });

  it("falls back to Investigate", () => {
    expect(composeGuidance({ ...signals, retryLikelihood: 0.74, changeRequiredLikelihood: 0.74 }, defaults))
      .toEqual({ rule: 3, guidance: "Investigate" });
  });

  it("gives the samples one of each guidance with default thresholds", () => {
    const outcomes = SAMPLE_FAILURES.map(sample => composeGuidance(sample, defaults).guidance);
    expect(outcomes).toEqual(["Investigate", "RetryMayHelp", "ChangeLikelyRequired", "Uncertain"]);
  });

  it("keeps sample distributions valid for question set v1", () => {
    for (const sample of SAMPLE_FAILURES) {
      expect(Object.keys(sample.categoryProbabilities).sort()).toEqual(FAILURE_CATEGORIES.map(item => item.id).sort());
      expect(Object.values(sample.categoryProbabilities).reduce((sum, value) => sum + value, 0)).toBeCloseTo(1, 3);
      expect(sample.categoryConfidence).toBe(Math.max(...Object.values(sample.categoryProbabilities)));
    }
  });
});
