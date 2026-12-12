# Contributing

Thanks for your interest in contributing to EV Charge Tracker.

## Development Setup

- Backend: .NET 10 SDK
- Frontend: Node.js 18+

### Run locally

```bash
# Backend
cd backend/CarCharge.Api

dotnet run
```

```bash
# Frontend
cd frontend
npm install
npm run dev
```

## Pull Requests

- Keep changes focused and explain the rationale.
- Update documentation for user-facing changes.
- Add tests when feasible (especially for new logic).
- Ensure `npm run lint` and `dotnet build` pass before requesting review.
## Running Tests

```bash
# Backend tests
cd backend
dotnet test CarCharge.Api.Tests/CarCharge.Api.Tests.csproj
```


## Code Style

- C#: follow standard .NET conventions and nullable reference types.
- React: keep components small and predictable; prefer function components.
- Python: prefer explicit typing where practical; avoid hidden side effects.

## License

By contributing, you agree that your contributions will be licensed under
GPL-3.0-or-later.
