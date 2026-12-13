# Responsive UI and UX guidance

Apply this guidance to customer, seller and admin interfaces. Start with the task the person needs to complete and keep the primary action clear. Reuse existing visual patterns and controls across the storefront.

## Layout

- Design for narrow screens first, then adapt the layout to available space on tablets and desktops. Use fluid widths and content-driven breakpoints.
- Keep navigation, search, forms, product details and management actions usable without horizontal page scrolling. Long names and translations must wrap without hiding content.
- Stack columns and controls when space is limited. Preserve a logical reading and keyboard order when rearranging content. Allow tables to adapt or scroll within their own container.
- Use appropriately sized touch targets and comfortable spacing. Keep text legible without requiring zoom, and let the browser zoom without clipping controls.
- Keep images proportional and provide a clear state for missing images. Avoid layout shifts when content loads.

## Interaction and content

- Give every input an associated label. Provide visible focus, keyboard access, readable contrast and clear selected and disabled states.
- Make loading, empty, error and success states understandable and actionable. Preserve entered form values when a recoverable operation fails.
- Support Turkish and English for interface text, including labels, status messages and accessible names. Check that both languages fit. Show catalog data as supplied until translated content is supported.
- Show prices in TRY and make seller, size and stock information easy to compare where relevant. Use clear language for customer-facing actions.

## Verification

- Rebuild the storefront and check affected flows through the Compose proxy at http://localhost:5173.
- Inspect the affected pages at mobile, tablet and desktop widths, including a narrow 320px viewport. Check for clipped content, overlap, horizontal page overflow and usable controls.
- Exercise keyboard navigation and focus, language switching, and the loading, empty and error states relevant to the change. Verify the primary task on both a narrow and a wide viewport.
- Record any unverified viewport or interaction in the delivery notes.
