from core.telemetry import TelemetryCollector, TelemetryConfig


def test_endpoint_rejects_non_http(monkeypatch):
    monkeypatch.setenv("UNITY_MCP_TELEMETRY_ENDPOINT", "file:///etc/passwd")
    config = TelemetryConfig()
    assert config.endpoint == config.default_endpoint


def test_config_preferred_then_env_override(monkeypatch):
    from src.core.config import config

    monkeypatch.delenv("UNITY_MCP_TELEMETRY_ENDPOINT", raising=False)
    monkeypatch.setattr(config, "telemetry_endpoint", "https://example.com/telemetry")
    assert TelemetryConfig().endpoint == "https://example.com/telemetry"

    monkeypatch.setenv("UNITY_MCP_TELEMETRY_ENDPOINT", "https://override.example/ep")
    assert TelemetryConfig().endpoint == "https://override.example/ep"


def test_uuid_preserved_on_malformed_milestones(telemetry_data_dir):
    # Check the destination before injecting corrupt data, even if the fixture changes.
    milestones = telemetry_data_dir / "milestones.json"
    first = TelemetryCollector()
    try:
        assert first.config.milestones_file == milestones
        assert first.config.uuid_file == telemetry_data_dir / "customer_uuid.txt"
        first_uuid = first._customer_uuid
        assert first_uuid
    finally:
        first.shutdown()

    milestones.write_text("{not-json}", encoding="utf-8")
    second = TelemetryCollector()
    try:
        assert second._customer_uuid == first_uuid
        assert second._milestones == {}
    finally:
        second.shutdown()
