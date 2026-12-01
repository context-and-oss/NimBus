import { describe, expect, it } from "vitest";
import { CORRECTION_PLACEHOLDERS, evidenceChoices, followBindingChange, validateCorrectionSettings } from "./correction-settings";

const bindings = [
  { eventTypeId: "CrmAccountCreated", payloadPath: "$.AccountId", entity: "customer" },
  { eventTypeId: "CrmContactCreated", payloadPath: "$.ContactId", entity: "contact" },
];

const setting = (eventTypeId: string, payloadPath: string, evidenceRecordPath?: string, evidenceField?: string) => ({
  eventTypeId,
  payloadPath,
  evidenceRecordPath,
  evidenceField,
});

describe("correction settings", () => {
  it("accepts a path with and without an evidence source, and none at all", () => {
    expect(validateCorrectionSettings([setting("CrmAccountCreated", "$.CountryCode", "$.AccountId", "country")], bindings)).toBeUndefined();
    expect(validateCorrectionSettings([setting("CrmAccountCreated", "$.Address.Street")], bindings)).toBeUndefined();
    expect(validateCorrectionSettings([], bindings)).toBeUndefined();
  });

  it.each([
    [setting("", ""), "is empty"],
    [setting("", "$.CountryCode"), "event type is empty"],
    [setting("CrmAccountCreated", ""), "payload path is empty"],
    [setting("CrmAccountCreated", "$.Lines[0].Code"), "dotted path"],
    [setting("CrmAccountCreated", "CountryCode"), "dotted path"],
    [setting("CrmAccountCreated", "$.CountryCode", "$.AccountId"), "both"],
    [setting("CrmAccountCreated", "$.CountryCode", undefined, "country"), "both"],
    [setting("CrmAccountCreated", "$.CountryCode", "$.ContactId", "country"), "not a record binding of CrmAccountCreated"],
    [setting("CrmAccountCreated", "$.CountryCode", "$.AccountId", "country code"), "evidence field"],
  ])("refuses %o", (s, reason) => {
    expect(validateCorrectionSettings([s], bindings)).toContain(reason);
  });

  it("refuses the same path twice for one event type, whatever its case, naming both rows", () => {
    const message = validateCorrectionSettings(
      [setting("CrmAccountCreated", "$.CountryCode"), setting("crmaccountcreated", "$.countrycode")],
      bindings,
    );
    expect(message).toBe("Correctable field 2: the path $.countrycode is already correctable for crmaccountcreated in correctable field 1.");
  });

  it("offers the record bindings of the row's event type as evidence sources", () => {
    expect(evidenceChoices("crmaccountcreated", bindings)).toEqual([{ payloadPath: "$.AccountId", entity: "customer" }]);
    expect(evidenceChoices("", bindings)).toEqual([]);
  });

  it("moves an evidence source with its binding's path, and clears it when the binding goes or changes event type", () => {
    const before = { eventTypeId: "CrmAccountCreated", payloadPath: "$.AccountId", entity: "customer" };
    const settings = [
      setting("CrmAccountCreated", "$.CountryCode", "$.AccountId", "country"),
      setting("CrmAccountCreated", "$.Name"),
      setting("CrmContactCreated", "$.Phone", "$.AccountId", "phone"),
    ];

    const moved = followBindingChange(settings, before, { ...before, payloadPath: "$.Account.Id" });
    expect(moved[0]).toMatchObject({ evidenceRecordPath: "$.Account.Id", evidenceField: "country" });
    expect(moved[1]).toEqual(settings[1]);
    expect(moved[2]).toEqual(settings[2]);

    const removed = followBindingChange(settings, before, undefined);
    expect(removed[0]).toMatchObject({ evidenceRecordPath: "", evidenceField: "" });

    const retyped = followBindingChange(settings, before, { ...before, eventTypeId: "CrmAccountUpdated" });
    expect(retyped[0]).toMatchObject({ evidenceRecordPath: "", evidenceField: "" });
  });

  it("uses placeholders that read as examples", () => {
    for (const placeholder of Object.values(CORRECTION_PLACEHOLDERS)) expect(placeholder).toMatch(/^e\.g\. /);
  });
});
