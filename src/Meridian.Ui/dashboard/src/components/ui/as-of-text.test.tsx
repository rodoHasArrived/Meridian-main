import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { AsOfText } from "@/components/ui/as-of-text";

describe("AsOfText", () => {
  it("renders a calendar day as that day", () => {
    render(<AsOfText value="2026-11-12" />);

    const day = screen.getByText("2026-11-12");
    expect(day.tagName).toBe("TIME");
    expect(day).toHaveAttribute("datetime", "2026-11-12");
  });

  it("renders an instant at midnight UTC as its UTC day, whatever the offset it was written in", () => {
    const { rerender } = render(<AsOfText value="2026-11-12T00:00:00Z" />);
    expect(screen.getByText("2026-11-12")).toHaveAttribute("datetime", "2026-11-12");

    rerender(<AsOfText value="2026-11-12T02:00:00+02:00" />);
    expect(screen.getByText("2026-11-12")).toHaveAttribute("datetime", "2026-11-12");
  });

  it("keeps the time of day of any other instant", () => {
    render(<AsOfText value="2026-11-12T10:00:00Z" />);

    const instant = screen.getByText("Nov 12, 2026, 10:00:00 UTC");
    expect(instant.tagName).toBe("TIME");
    expect(instant).toHaveAttribute("datetime", "2026-11-12T10:00:00Z");
  });

  it("renders text that is neither a day nor an instant as given", () => {
    render(<AsOfText value="Latest retained close" data-testid="as-of" />);

    const text = screen.getByTestId("as-of");
    expect(text.tagName).toBe("SPAN");
    expect(text).toHaveTextContent("Latest retained close");
  });

  it("renders nothing visible for an absent value", () => {
    render(<AsOfText value={null} data-testid="as-of" />);

    expect(screen.getByTestId("as-of")).toBeEmptyDOMElement();
  });
});
