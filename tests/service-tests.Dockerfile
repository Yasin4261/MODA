FROM mcr.microsoft.com/dotnet/sdk:10.0

WORKDIR /src

COPY global.json ./
COPY backend/Infrastructure/ backend/Infrastructure/
COPY backend/Moda.Checkout/ backend/Moda.Checkout/
COPY backend/Moda.Identity/ backend/Moda.Identity/
COPY backend/Moda.Inventory/ backend/Moda.Inventory/
COPY backend/Moda.Payments/ backend/Moda.Payments/
COPY tests/Moda.Checkout.Tests/ tests/Moda.Checkout.Tests/
COPY tests/Moda.Identity.Tests/ tests/Moda.Identity.Tests/
COPY tests/Moda.Inventory.Tests/ tests/Moda.Inventory.Tests/
COPY tests/Moda.Payments.Tests/ tests/Moda.Payments.Tests/
COPY tests/Moda.TestSupport/ tests/Moda.TestSupport/
COPY tests/Moda.ServiceTests.slnx tests/Moda.ServiceTests.slnx

RUN dotnet restore tests/Moda.ServiceTests.slnx

ENTRYPOINT ["dotnet", "test", "tests/Moda.ServiceTests.slnx", "--no-restore"]
