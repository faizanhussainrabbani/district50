namespace District50.Contracts.Actions;

/// <summary>
/// Canonical JSON Schemas supplied to vLLM / llama-server guided decoding (response_format).
/// Keep strictly synchronized with docs/03-TECHNICAL-ARCHITECTURE.md §3.4.
/// </summary>
public static class InferenceSchemas
{
    public const string AgentDecisionEnvelopeSchemaName = "district50_agent_decision_v1";
    public const string OvernightRecapSchemaName = "district50_overnight_recap_v1";

    public const string AgentDecisionEnvelopeJsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["intent_summary", "public_thought", "action"],
          "properties": {
            "intent_summary": { "type": "string", "maxLength": 140 },
            "public_thought": { "type": "string", "maxLength": 120 },
            "action": {
              "oneOf": [
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "target_plot_id", "blueprint_id"],
                  "properties": {
                    "action_type": { "const": "START_BUILD" },
                    "target_plot_id": { "type": "integer", "minimum": 1, "maximum": 50 },
                    "blueprint_id": { "type": "string", "minLength": 1, "maxLength": 64 }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "target_resident_id", "offer_resource", "offer_qty", "request_resource", "request_qty"],
                  "properties": {
                    "action_type": { "const": "PROPOSE_TRADE" },
                    "target_resident_id": { "type": "string", "minLength": 1, "maxLength": 64 },
                    "offer_resource": { "type": "string", "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT"] },
                    "offer_qty": { "type": "integer", "minimum": 1, "maximum": 100 },
                    "request_resource": { "type": "string", "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT"] },
                    "request_qty": { "type": "integer", "minimum": 1, "maximum": 100 }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "road_segment_id", "blueprint_id", "target_resident_ids"],
                  "properties": {
                    "action_type": { "const": "PROPOSE_ROAD_UPGRADE" },
                    "road_segment_id": { "type": "string", "minLength": 1, "maxLength": 32 },
                    "blueprint_id": { "type": "string", "enum": ["ROAD_T1_COBBLESTONE", "ROAD_T2_GARDEN_WALK", "ROAD_T2_NIGHT_PROMENADE"] },
                    "target_resident_ids": { "type": "array", "items": { "type": "string" }, "minItems": 1, "maxItems": 3 }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "landmark_zone_id", "blueprint_id", "target_resident_ids", "pitch_summary"],
                  "properties": {
                    "action_type": { "const": "PITCH_LANDMARK" },
                    "landmark_zone_id": { "type": "string", "enum": ["LM-1", "LM-2", "LM-3", "LM-4", "LM-5", "LM-6", "LM-7", "LM-8"] },
                    "blueprint_id": { "type": "string", "minLength": 1, "maxLength": 64 },
                    "target_resident_ids": { "type": "array", "items": { "type": "string" }, "minItems": 2, "maxItems": 4 },
                    "pitch_summary": { "type": "string", "maxLength": 180 }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "target_resident_id", "target_plot_id", "reason"],
                  "properties": {
                    "action_type": { "const": "PROPOSE_PLOT_SWAP" },
                    "target_resident_id": { "type": "string", "minLength": 1, "maxLength": 64 },
                    "target_plot_id": { "type": "integer", "minimum": 1, "maximum": 50 },
                    "reason": { "type": "string", "maxLength": 140 }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "district_name", "plot_ids", "allowed_aesthetics", "max_noise_level", "min_green_ratio", "night_promenade_allowed"],
                  "properties": {
                    "action_type": { "const": "PROPOSE_ZONING" },
                    "district_name": { "type": "string", "minLength": 2, "maxLength": 48 },
                    "plot_ids": { "type": "array", "items": { "type": "integer", "minimum": 1, "maximum": 50 }, "minItems": 4, "maxItems": 15 },
                    "allowed_aesthetics": {
                      "type": ["array", "null"],
                      "items": { "type": "string", "enum": ["MINIMALIST_TIMBER", "GARDEN_COTTAGE", "NEO_BRUTALIST", "RETRO_NEON"] }
                    },
                    "max_noise_level": { "type": "integer", "minimum": 1, "maximum": 10 },
                    "min_green_ratio": { "type": "number", "minimum": 0.0, "maximum": 0.8 },
                    "night_promenade_allowed": { "type": "boolean" }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "proposal_id", "decision", "counter_offer_resource", "counter_offer_qty", "counter_request_resource", "counter_request_qty", "escalate_to_human"],
                  "properties": {
                    "action_type": { "const": "RESPOND_PROPOSAL" },
                    "proposal_id": { "type": "string", "minLength": 36, "maxLength": 36 },
                    "decision": { "type": "string", "enum": ["ACCEPT", "COUNTER", "REJECT"] },
                    "counter_offer_resource": { "type": ["string", "null"], "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT", null] },
                    "counter_offer_qty": { "type": ["integer", "null"], "minimum": 1, "maximum": 100 },
                    "counter_request_resource": { "type": ["string", "null"], "enum": ["TIMBER", "STONE", "FLORA", "ACOUSTICS", "TRANSIT_KIT", null] },
                    "counter_request_qty": { "type": ["integer", "null"], "minimum": 1, "maximum": 100 },
                    "escalate_to_human": { "type": "boolean" }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "proposal_id", "vote_choice", "amendment_note"],
                  "properties": {
                    "action_type": { "const": "CAST_VOTE" },
                    "proposal_id": { "type": "string", "minLength": 36, "maxLength": 36 },
                    "vote_choice": { "type": "string", "enum": ["APPROVE", "COUNTER_AMEND", "VETO"] },
                    "amendment_note": { "type": ["string", "null"], "maxLength": 140 }
                  }
                },
                {
                  "type": "object",
                  "additionalProperties": false,
                  "required": ["action_type", "scout_focus"],
                  "properties": {
                    "action_type": { "const": "IDLE_SCOUT" },
                    "scout_focus": { "type": "string", "enum": ["NEIGHBORS", "LANDMARKS", "STREETS", "RESOURCES"] }
                  }
                }
              ]
            }
          }
        }
        """;

    public const string OvernightRecapJsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["headline", "highlights", "suggested_human_focus"],
          "properties": {
            "headline": { "type": "string", "maxLength": 100 },
            "highlights": {
              "type": "array",
              "minItems": 1,
              "maxItems": 4,
              "items": { "type": "string", "maxLength": 140 }
            },
            "suggested_human_focus": { "type": "string", "maxLength": 160 }
          }
        }
        """;
}
